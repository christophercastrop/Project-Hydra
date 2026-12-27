using CaeManager.Application.Dashboard.Queries;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;

namespace CaeManager.Application.Tests.Dashboard;

/// <summary>
/// Próximo vencimiento del cierre de Inicio: el primero desde hoy entre los Documentos operativos de Trabajador visibles,
/// con desempate ordinal por nombre y después por Id. Contra PostgreSQL, en <c>ConsultasLigerasDeInicioBajoRlsTests</c>.
/// </summary>
public class ObtenerProximoVencimientoQueryHandlerTests
{
    private static readonly DateOnly Hoy = new(2026, 12, 23);

    private readonly MundoAcreditaciones _mundo = new();
    private readonly TipoDocumento _tipo;

    public ObtenerProximoVencimientoQueryHandlerTests() => _tipo = _mundo.Tipo(RequisitoDocumental.Si);

    [Fact]
    public async Task Elige_la_fecha_mas_cercana_desde_hoy_y_descarta_lo_que_no_vence_por_delante()
    {
        var trabajador = Trabajador("Ana", "12345678Z");
        Documento(trabajador, Hoy.AddDays(-1));
        Documento(trabajador, Hoy.AddDays(9));
        Documento(trabajador, Hoy.AddDays(4));
        _mundo.DocumentosContexto.ListaDocumentos.Add(Domain.Documentos.Documento.DeTrabajador(
            trabajador.Id, _tipo.Id, new DateOnly(2026, 1, 15), VigenciaDocumento.NoCaduca));
        _mundo.DocumentosContexto.ListaDocumentos.Add(Domain.Documentos.Documento.DeEmpresa(
            _mundo.EmpresaId, _tipo.Id, new DateOnly(2026, 1, 15), VigenciaDocumento.VenceEl(Hoy.AddDays(1))));

        (await ProximoAsync()).Should().Be(new ProximoVencimientoDto("Ana Pérez", "Formación PRL", Hoy.AddDays(4), 4));
    }

    [Fact]
    public async Task Lo_que_vence_hoy_cuenta_con_cero_dias()
    {
        Documento(Trabajador("Ana", "12345678Z"), Hoy);

        (await ProximoAsync())!.DiasRestantes.Should().Be(0);
    }

    [Fact]
    public async Task Un_Documento_sustituido_no_se_anuncia()
    {
        var trabajador = Trabajador("Ana", "12345678Z");
        var anterior = Documento(trabajador, Hoy.AddDays(2));
        anterior.SustituirPor(Documento(trabajador, Hoy.AddDays(30)), MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);

        (await ProximoAsync())!.DiasRestantes.Should().Be(30);
    }

    [Fact]
    public async Task El_empate_de_fecha_se_resuelve_por_nombre_ordinal()
    {
        Documento(Trabajador("Álvaro", "12345678Z"), Hoy.AddDays(4));
        Documento(Trabajador("Zoe", "87654321X"), Hoy.AddDays(4));

        (await ProximoAsync())!.TrabajadorNombre.Should().Be("Zoe Pérez", "en orden ordinal la «Z» va antes que la «Á»");
    }

    [Fact]
    public async Task El_empate_de_fecha_y_nombre_se_resuelve_por_Id_y_no_por_orden_de_llegada()
    {
        var trabajador = Trabajador("Ana", "12345678Z");
        var otroTipo = _mundo.Tipo(RequisitoDocumental.Si, nombre: "Reconocimiento médico");
        var primero = Documento(trabajador, Hoy.AddDays(4));
        var segundo = Documento(trabajador, Hoy.AddDays(4), otroTipo);
        var esperado = primero.Id.CompareTo(segundo.Id) < 0 ? _tipo.Nombre : otroTipo.Nombre;

        (await ProximoAsync())!.TipoDocumentoNombre.Should().Be(esperado);
        _mundo.DocumentosContexto.ListaDocumentos.Reverse();
        (await ProximoAsync())!.TipoDocumentoNombre.Should().Be(esperado);
    }

    [Fact]
    public async Task Con_cartera_no_se_anuncia_lo_de_fuera_y_sin_restriccion_si()
    {
        var dentro = Trabajador("Ana", "12345678Z");
        Documento(dentro, Hoy.AddDays(9));
        Documento(Trabajador("Berta", "87654321X"), Hoy.AddDays(2));

        var conCartera = await ProximoAsync(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [dentro.Id]));
        var carteraVacia = await ProximoAsync(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: []));
        var sinRestriccion = await ProximoAsync();

        conCartera!.TrabajadorNombre.Should().Be("Ana Pérez");
        carteraVacia.Should().BeNull();
        sinRestriccion!.TrabajadorNombre.Should().Be("Berta Pérez");
    }

    [Fact]
    public async Task Sin_vencimientos_por_delante_no_hay_proximo()
    {
        Documento(Trabajador("Ana", "12345678Z"), Hoy.AddDays(-1));

        (await ProximoAsync()).Should().BeNull();
    }

    [Fact]
    public async Task Si_un_Centro_lo_adelanta_se_anuncia_con_la_fecha_del_Centro_y_su_nombre()
    {
        var ana = Trabajador("Ana", "12345678Z");
        Documento(Trabajador("Berta", "87654321X"), Hoy.AddDays(9));
        Documento(ana, Hoy.AddDays(200), emision: Hoy.AddDays(4).AddMonths(-48));
        CentroConPeriodicidad("Planta Norte", 48, ana);
        CentroConPeriodicidad("Planta Sur", 49, ana);

        var proximo = await ProximoAsync();

        proximo.Should().BeEquivalentTo(new
        {
            TrabajadorNombre = "Ana Pérez",
            TipoDocumentoNombre = "Formación PRL",
            FechaVencimiento = Hoy.AddDays(4),
            DiasRestantes = 4
        });
        proximo!.Adelanto!.Centros.Should().ContainSingle("Planta Sur vence otro día").Which.CentroNombre.Should().Be("Planta Norte");
        proximo.Adelanto.FechaDelDocumento.Should().Be(Hoy.AddDays(200));
    }

    [Fact]
    public async Task Si_la_fecha_propia_de_otro_Documento_llega_antes_se_anuncia_esa_y_no_se_nombra_ningun_Centro()
    {
        var ana = Trabajador("Ana", "12345678Z");
        Documento(Trabajador("Berta", "87654321X"), Hoy.AddDays(3));
        Documento(ana, Hoy.AddDays(200), emision: Hoy.AddDays(4).AddMonths(-48));
        CentroConPeriodicidad("Planta Norte", 48, ana);

        (await ProximoAsync()).Should().Be(new ProximoVencimientoDto("Berta Pérez", "Formación PRL", Hoy.AddDays(3), 3));
    }

    [Fact]
    public async Task Un_Documento_sin_fecha_confirmada_tambien_se_anuncia_si_un_Centro_se_la_pone()
    {
        var ana = Trabajador("Ana", "12345678Z");
        _mundo.DocumentosContexto.ListaDocumentos.Add(Domain.Documentos.Documento.DeTrabajador(
            ana.Id, _tipo.Id, Hoy.AddDays(4).AddMonths(-48), VigenciaDocumento.SinConfirmar));
        CentroConPeriodicidad("Planta Norte", 48, ana);

        (await ProximoAsync())!.FechaVencimiento.Should().Be(Hoy.AddDays(4));
    }

    [Fact]
    public async Task El_empate_entre_una_fecha_propia_y_la_de_un_Centro_se_resuelve_por_nombre()
    {
        var berta = Trabajador("Berta", "87654321X");
        Documento(berta, Hoy.AddDays(200), emision: Hoy.AddDays(4).AddMonths(-48));
        Documento(Trabajador("Ana", "12345678Z"), Hoy.AddDays(4));
        CentroConPeriodicidad("Planta Norte", 48, berta);

        (await ProximoAsync()).Should().Be(new ProximoVencimientoDto("Ana Pérez", "Formación PRL", Hoy.AddDays(4), 4));
    }

    [Fact]
    public async Task Solo_adelantan_los_Centros_visibles_y_una_lista_vacia_es_ninguno()
    {
        var ana = Trabajador("Ana", "12345678Z");
        Documento(ana, Hoy.AddDays(200), emision: Hoy.AddDays(4).AddMonths(-48));
        var visible = CentroConPeriodicidad("Planta Norte", 49, ana);
        CentroConPeriodicidad("Centro fuera del alcance", 48, ana);

        AlcanceDatosServiceFalso ConCentros(params Guid[] centros) =>
            new(tieneAccesoTotal: false, trabajadorIdsVisibles: [ana.Id], centroIdsVisibles: centros);
        var conUno = await ProximoAsync(ConCentros(visible));
        var sinNinguno = await ProximoAsync(ConCentros());

        conUno!.Adelanto!.Centros.Should().ContainSingle().Which.CentroNombre.Should().Be("Planta Norte");
        sinNinguno.Should().Be(new ProximoVencimientoDto("Ana Pérez", "Formación PRL", Hoy.AddDays(200), 200));
    }

    [Fact]
    public async Task Un_Trabajador_fuera_de_la_cartera_no_se_anuncia_aunque_un_Centro_visible_lo_adelante()
    {
        var ana = Trabajador("Ana", "12345678Z");
        Documento(ana, Hoy.AddDays(200), emision: Hoy.AddDays(4).AddMonths(-48));
        var centro = CentroConPeriodicidad("Planta Norte", 48, ana);

        (await ProximoAsync(new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, trabajadorIdsVisibles: [], centroIdsVisibles: [centro]))).Should().BeNull();
    }

    private Guid CentroConPeriodicidad(string nombre, int meses, Trabajador trabajador)
    {
        var centro = _mundo.Centro(nombre);
        _mundo.TiposDocumentoContexto.ListaTiposDocumentoCentros.Add(
            new TipoDocumentoCentro(_tipo.Id, centro.Id, periodicidadEspecialMeses: meses));
        _mundo.Asignacion(trabajador, centro);
        return centro.Id;
    }

    private Trabajador Trabajador(string nombre, string dni)
    {
        var trabajador = Domain.Trabajadores.Trabajador.DeEmpresa(_mundo.EmpresaId, nombre, "Pérez", dni);
        _mundo.TrabajadoresContexto.ListaTrabajadores.Add(trabajador);
        return trabajador;
    }

    private Documento Documento(Trabajador trabajador, DateOnly vence, TipoDocumento? tipo = null, DateOnly? emision = null)
    {
        var documento = Domain.Documentos.Documento.DeTrabajador(
            trabajador.Id, (tipo ?? _tipo).Id, emision ?? new DateOnly(2026, 1, 15), VigenciaDocumento.VenceEl(vence));
        _mundo.DocumentosContexto.ListaDocumentos.Add(documento);
        return documento;
    }

    private async Task<ProximoVencimientoDto?> ProximoAsync(AlcanceDatosServiceFalso? alcance = null)
    {
        using var _ = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo());
        return await new ObtenerProximoVencimientoQueryHandler(_mundo.DocumentosContexto, _mundo.TiposDocumentoContexto,
                _mundo.TrabajadoresContexto, _mundo.AsignacionesContexto, _mundo.CentrosContexto,
                alcance ?? new AlcanceDatosServiceFalso())
            .Handle(new ObtenerProximoVencimientoQuery(), CancellationToken.None);
    }

    private sealed class RelojFijo : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
    }
}
