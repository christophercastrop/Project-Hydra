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

    private Trabajador Trabajador(string nombre, string dni)
    {
        var trabajador = Domain.Trabajadores.Trabajador.DeEmpresa(_mundo.EmpresaId, nombre, "Pérez", dni);
        _mundo.TrabajadoresContexto.ListaTrabajadores.Add(trabajador);
        return trabajador;
    }

    private Documento Documento(Trabajador trabajador, DateOnly vence, TipoDocumento? tipo = null)
    {
        var documento = Domain.Documentos.Documento.DeTrabajador(
            trabajador.Id, (tipo ?? _tipo).Id, new DateOnly(2026, 1, 15), VigenciaDocumento.VenceEl(vence));
        _mundo.DocumentosContexto.ListaDocumentos.Add(documento);
        return documento;
    }

    private async Task<ProximoVencimientoDto?> ProximoAsync(AlcanceDatosServiceFalso? alcance = null)
    {
        using var _ = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojFijo());
        return await new ObtenerProximoVencimientoQueryHandler(_mundo.DocumentosContexto, _mundo.TiposDocumentoContexto,
                _mundo.TrabajadoresContexto, alcance ?? new AlcanceDatosServiceFalso())
            .Handle(new ObtenerProximoVencimientoQuery(), CancellationToken.None);
    }

    private sealed class RelojFijo : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
    }
}
