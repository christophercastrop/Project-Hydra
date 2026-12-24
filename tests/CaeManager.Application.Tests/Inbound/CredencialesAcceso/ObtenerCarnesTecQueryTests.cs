using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Application.Inbound.CredencialesAcceso.Queries.ObtenerCarnesTec;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.CredencialesAcceso;

/// <summary>
/// El carné del Trabajador del Tenant TEC (AF-04) sin base de datos: qué se firma (credencial, serie y Centros con la fecha
/// máxima: el fin del contrato en cada Centro, con un máximo de un año), que un carné no disponible no lleva QR, que el
/// nombre sale del Trabajador propio y que sin ParticipanteTec o sin ser Administrador no se lee ni se firma nada. Que la
/// lectura entre Tenants solo dé credenciales del Tenant TEC del contexto firmado lo mide la integración (solo en CI).
/// </summary>
public class ObtenerCarnesTecQueryTests
{
    private readonly DateOnly _hoy = DiaDeNegocio.Hoy();
    private readonly DateTime _fechaDatos = DiaDeNegocio.InicioEnUtc(DiaDeNegocio.Hoy()).AddHours(8);
    private readonly Guid _tce = Guid.NewGuid();
    private readonly TrabajadoresQueryContextFalso _trabajadores = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly Empresa _propia = new("Montajes Moncayo S.L.");
    private readonly Trabajador _luis;
    private readonly FirmanteFalso _firmante = new();

    public ObtenerCarnesTecQueryTests()
    {
        _luis = Trabajador.DeEmpresa(_propia.Id, "Luis", "Gómez Ara", "12345678Z");
        _empresas.ListaEmpresas.Add(_propia);
        _trabajadores.ListaTrabajadores.Add(_luis);
    }

    private sealed class LectorFalso(IReadOnlyList<CredencialTecDto> filas,
        Func<IReadOnlyList<CredencialTecDto>>? releer = null) : ILectorCredencialesTec
    {
        public int Llamadas { get; private set; }

        public Dictionary<Guid, ColorCarne> Colores { get; } = [];
        public int LecturasDeColor { get; private set; }

        public Task<IReadOnlyDictionary<Guid, ColorCarne>> ColoresAsync(CancellationToken cancellationToken = default)
        {
            LecturasDeColor++;
            return Task.FromResult<IReadOnlyDictionary<Guid, ColorCarne>>(Colores);
        }

        public Task<IReadOnlyList<CredencialTecDto>> CredencialesAsync(CancellationToken cancellationToken = default)
        {
            Llamadas++;
            return Task.FromResult(Llamadas == 1 || releer is null ? filas : releer());
        }
    }

    private sealed class FirmanteFalso : IFirmanteCredencialAcceso
    {
        public List<CredencialParaFirmar> Firmadas { get; } = [];

        public IReadOnlyList<string> Firmar(CredencialParaFirmar credencial)
        {
            Firmadas.Add(credencial);
            return [$"token-{credencial.CredencialId:N}-{credencial.Serie}"];
        }

        public CredencialVerificada? Verificar(string? token) => throw new NotSupportedException();

        public IReadOnlyList<ClavePublicaCredencial> ClavesPublicasVigentes() => throw new NotSupportedException();
    }

    private sealed class PuertaQueNiega : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    private CredencialTecDto Fila(Guid credencial, bool disponible, Guid centro, DateOnly? vigenteHasta, Guid? trabajador = null) =>
        new(credencial, _tce, "Logística Delta Sur", trabajador ?? _luis.Id, disponible, disponible ? 3 : null, centro,
            $"Centro {centro.ToString()[..4]}", vigenteHasta, _fechaDatos);

    private ObtenerCarnesTecQueryHandler Handler(
        LectorFalso lector, string rol = "Administrador", IAutorizacionInbound? puerta = null) =>
        new(lector, _firmante, _trabajadores, _empresas, new CurrentUserServiceFalso(Guid.NewGuid(), rol),
            puerta ?? new AutorizacionInboundQuePermite(), new TenantActualFijo(Guid.NewGuid()));

    [Theory]
    [InlineData("retirada")]
    [InlineData("serie")]
    [InlineData("centro")]
    [InlineData("fin")]
    [InlineData("revocada")]
    public async Task Solo_entrega_el_carne_que_sigue_vigente_tras_leer_los_datos_locales(string cambio)
    {
        var estable = Fila(Guid.NewGuid(), true, Guid.NewGuid(), null);
        var antes = Fila(Guid.NewGuid(), true, Guid.NewGuid(), null);
        var ahora = estable with { FechaDatosUtc = _fechaDatos.AddSeconds(1) };
        var lector = new LectorFalso([antes, estable], () => cambio switch
        {
            "retirada" => [ahora],
            "serie" => [ahora, antes with { Serie = 4 }],
            "centro" => [ahora, antes with { CentroId = Guid.NewGuid() }],
            "fin" => [ahora, antes with { VigenteHasta = _hoy }],
            "revocada" => [ahora, antes with { Disponible = false, Serie = null }],
            _ => throw new ArgumentOutOfRangeException(nameof(cambio))
        });

        var carnes = await Handler(lector).Handle(new(), default);

        carnes.Should().ContainSingle().Which.FechaDatosUtc.Should().Be(ahora.FechaDatosUtc);
        _firmante.Firmadas.Should().ContainSingle().Which.CredencialId.Should().Be(estable.CredencialId);
    }

    [Fact]
    public async Task El_carne_firmado_lleva_el_color_de_su_credencial_y_azul_si_la_empresa_no_ha_elegido()
    {
        var conColor = Fila(Guid.NewGuid(), true, Guid.NewGuid(), null);
        var sinColor = Fila(Guid.NewGuid(), true, Guid.NewGuid(), null);
        var lector = new LectorFalso([conColor, sinColor]) { Colores = { [conColor.CredencialId] = ColorCarne.Ciruela } };

        var carnes = await Handler(lector).Handle(new(), default);

        carnes.Single(c => c.CredencialId == conColor.CredencialId).Color.Should().Be(ColorCarne.Ciruela);
        carnes.Single(c => c.CredencialId == sinColor.CredencialId).Color.Should().Be(ColorCarne.Azul);
    }

    [Fact]
    public async Task La_lista_sin_firmar_no_lee_los_colores()
    {
        var lector = new LectorFalso([Fila(Guid.NewGuid(), true, Guid.NewGuid(), null)]);

        (await Handler(lector).Handle(new(FirmarQr: false), default)).Should().ContainSingle();

        lector.LecturasDeColor.Should().Be(0);
    }

    private sealed class PuertaRevocable : IAutorizacionInbound
    {
        public bool Permitida { get; set; } = true;
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(Permitida);
    }

    [Fact]
    public async Task Si_se_pierde_la_capacidad_en_la_segunda_lectura_no_firma_ni_devuelve_datos()
    {
        var fila = Fila(Guid.NewGuid(), true, Guid.NewGuid(), null);
        var puerta = new PuertaRevocable();
        var lector = new LectorFalso([fila], () =>
        {
            puerta.Permitida = false;
            return [fila];
        });

        (await Handler(lector, puerta: puerta).Handle(new(), default)).Should().BeEmpty();
        _firmante.Firmadas.Should().BeEmpty();
    }

    private sealed class RelojMovil(DateTimeOffset ahora) : TimeProvider
    {
        public DateTimeOffset Ahora { get; set; } = ahora;
        public override DateTimeOffset GetUtcNow() => Ahora;
    }

    [Fact]
    public async Task No_amplia_el_QR_si_cambia_el_dia_en_Madrid_durante_la_lectura()
    {
        var reloj = new RelojMovil(new DateTimeOffset(2026, 12, 17, 22, 59, 59, TimeSpan.Zero));
        using var flujo = DiaDeNegocio.FijarRelojEnEsteFlujo(reloj);
        var fila = Fila(Guid.NewGuid(), true, Guid.NewGuid(), null) with { FechaDatosUtc = reloj.Ahora.UtcDateTime };
        var lector = new LectorFalso([fila], () =>
        {
            reloj.Ahora = reloj.Ahora.AddSeconds(1);
            return [fila];
        });

        (await Handler(lector).Handle(new(), default)).Should().BeEmpty();
        lector.Llamadas.Should().Be(2);
        _firmante.Firmadas.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_PostgreSQL_ya_lee_el_dia_siguiente_no_emite_un_carne_anticipado(bool primera)
    {
        var fila = Fila(Guid.NewGuid(), true, Guid.NewGuid(), null);
        var futura = fila with { FechaDatosUtc = DiaDeNegocio.InicioEnUtc(_hoy.AddDays(1)) };
        var lector = new LectorFalso([primera ? futura : fila], () => [futura]);
        (await Handler(lector).Handle(new(), default)).Should().BeEmpty();
        _firmante.Firmadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Firma_la_serie_y_cada_Centro_hasta_el_fin_de_su_contrato_con_un_maximo_de_un_ano()
    {
        var credencial = Guid.NewGuid();
        var sinFin = Guid.NewGuid();
        var acabaHoy = Guid.NewGuid();
        var acabaMasTarde = Guid.NewGuid();
        var acabaElDiaDelTope = Guid.NewGuid();
        var acabaDespuesDelTope = Guid.NewGuid();
        var tope = _hoy.AddYears(1).AddDays(-1);
        var filas = new[]
        {
            Fila(credencial, true, sinFin, null),
            Fila(credencial, true, acabaHoy, _hoy),
            Fila(credencial, true, acabaMasTarde, _hoy.AddDays(30)),
            Fila(credencial, true, acabaElDiaDelTope, tope),
            Fila(credencial, true, acabaDespuesDelTope, tope.AddDays(1)),
        };
        var lector = new LectorFalso(filas);

        var carnes = await Handler(lector).Handle(new ObtenerCarnesTecQuery(), default);

        _firmante.Firmadas.Should().ContainSingle().Which.Should().BeEquivalentTo(new CredencialParaFirmar(credencial, 3,
            [
                new CentroConFechaMaxima(sinFin, tope), new CentroConFechaMaxima(acabaHoy, _hoy),
                new CentroConFechaMaxima(acabaMasTarde, _hoy.AddDays(30)), new CentroConFechaMaxima(acabaElDiaDelTope, tope),
                new CentroConFechaMaxima(acabaDespuesDelTope, tope),
            ]), "cada Centro lleva el fin de su contrato, y ni un contrato más largo ni uno sin fin pasan del año");
        var carne = carnes.Should().ContainSingle().Subject;
        carne.Disponible.Should().BeTrue();
        carne.Tokens.Should().Equal($"token-{credencial:N}-3");
        carne.ValidoHasta.Should().Be(tope);
        carne.FechaDatosUtc.Should().Be(_fechaDatos, "el carné enseña la fecha de los datos que leyó (D-2)");
        carne.TrabajadorNombre.Should().Be("Luis Gómez Ara", "el nombre es el del Trabajador propio, no la instantánea del Tenant TCE");
        carne.EmpresaNombre.Should().Be("Montajes Moncayo S.L.");
        carne.ClienteNombre.Should().Be("Logística Delta Sur");
        carne.Centros.Should().Equal(
            new CentroCarneTecDto(filas[0].CentroNombre, null, tope),
            new CentroCarneTecDto(filas[1].CentroNombre, _hoy, _hoy),
            new CentroCarneTecDto(filas[2].CentroNombre, _hoy.AddDays(30), _hoy.AddDays(30)),
            new CentroCarneTecDto(filas[3].CentroNombre, tope, tope),
            new CentroCarneTecDto(filas[4].CentroNombre, tope.AddDays(1), tope));
    }

    [Fact]
    public void La_vigencia_maxima_del_codigo_es_de_un_ano()
    {
        ObtenerCarnesTecQueryHandler.VigenciaMaximaAnios.Should().Be(1, "DECISION_LOG 2026-12-24, punto 1");
    }

    [Theory]
    [InlineData("2026-12-24", "2027-12-23")]
    [InlineData("2027-03-01", "2028-02-29")]
    [InlineData("2027-06-15", "2028-06-14")]
    [InlineData("2028-02-28", "2029-02-27")]
    [InlineData("2028-02-29", "2029-02-27")]
    [InlineData("2028-03-01", "2029-02-28")]
    public async Task El_ano_cuenta_el_dia_de_la_descarga_tambien_si_cruza_un_29_de_febrero(string hoy, string ultimoDia)
    {
        var dia = DateOnly.Parse(hoy, System.Globalization.CultureInfo.InvariantCulture);
        var ahora = DiaDeNegocio.InicioEnUtc(dia).AddHours(10);
        using var _ = DiaDeNegocio.FijarRelojEnEsteFlujo(new RelojMovil(new DateTimeOffset(ahora, TimeSpan.Zero)));
        var fila = Fila(Guid.NewGuid(), true, Guid.NewGuid(), null) with { FechaDatosUtc = ahora };

        var carne = (await Handler(new LectorFalso([fila])).Handle(new ObtenerCarnesTecQuery(), default)).Should().ContainSingle().Subject;

        var esperado = DateOnly.Parse(ultimoDia, System.Globalization.CultureInfo.InvariantCulture);
        carne.ValidoHasta.Should().Be(esperado);
        _firmante.Firmadas.Should().ContainSingle().Which.Centros.Should().ContainSingle().Which.FechaMaxima.Should().Be(esperado);
    }

    [Fact]
    public async Task Listar_sin_firmar_conserva_la_disponibilidad_y_las_fechas_de_la_descarga()
    {
        var lector = new LectorFalso([Fila(Guid.NewGuid(), true, Guid.NewGuid(), _hoy)]);
        var handler = Handler(lector);
        var listado = (await handler.Handle(new ObtenerCarnesTecQuery(FirmarQr: false), default)).Single();
        _firmante.Firmadas.Should().BeEmpty();
        listado.Tokens.Should().BeEmpty();
        listado.Disponible.Should().BeTrue();
        listado.ValidoHasta.Should().Be(_hoy);
        var descarga = (await handler.Handle(new ObtenerCarnesTecQuery(), default)).Single();
        _firmante.Firmadas.Should().ContainSingle();
        descarga.Tokens.Should().NotBeEmpty();
        listado.Should().BeEquivalentTo(descarga, opciones => opciones.Excluding(c => c.Tokens));
    }

    [Fact]
    public async Task El_documento_de_identidad_no_sale_en_el_carne_ni_entero_ni_en_parte()
    {
        var disponible = Fila(Guid.NewGuid(), true, Guid.NewGuid(), null);
        var retirado = Fila(Guid.NewGuid(), false, Guid.NewGuid(), null);

        var carnes = await Handler(new LectorFalso([disponible, retirado])).Handle(new ObtenerCarnesTecQuery(), default);

        carnes.Should().HaveCount(2);
        System.Text.Json.JsonSerializer.Serialize(carnes).Should().NotContain("12345678").And.NotContain("678Z");
    }

    [Fact]
    public async Task Un_carne_no_disponible_no_se_firma_ni_lleva_QR_ni_fecha()
    {
        var lector = new LectorFalso([Fila(Guid.NewGuid(), false, Guid.NewGuid(), null)]);

        var carne = (await Handler(lector).Handle(new ObtenerCarnesTecQuery(), default)).Should().ContainSingle().Subject;

        carne.Disponible.Should().BeFalse();
        carne.Tokens.Should().BeEmpty();
        carne.ValidoHasta.Should().BeNull();
        carne.Centros.Should().OnlyContain(c => c.FinAcceso == null && c.ValidoHastaQr == null);
        _firmante.Firmadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Cada_Tenant_TCE_da_su_propio_carne_aunque_sea_el_mismo_Trabajador()
    {
        var otroTce = Guid.NewGuid();
        var primera = Fila(Guid.NewGuid(), true, Guid.NewGuid(), null);
        var segunda = Fila(Guid.NewGuid(), true, Guid.NewGuid(), null) with { TenantTceId = otroTce, TenantTceNombre = "Frío Industrial Cierzo" };

        var carnes = await Handler(new LectorFalso([primera, segunda])).Handle(new ObtenerCarnesTecQuery(), default);

        carnes.Select(c => c.TenantTceId).Should().Equal(_tce, otroTce);
        _firmante.Firmadas.Select(f => f.CredencialId).Should().Equal(primera.CredencialId, segunda.CredencialId);
    }

    [Fact]
    public async Task Un_Trabajador_eliminado_anonimizado_o_que_no_es_del_Tenant_TEC_no_da_carne()
    {
        var eliminado = Trabajador.DeEmpresa(_propia.Id, "Ana", "Pérez", "00000000T");
        eliminado.MarcarComoEliminado(Guid.NewGuid());
        var anonimizado = Trabajador.DeEmpresa(_propia.Id, "Eva", "Ruiz", "11111111H");
        anonimizado.Anonimizar(DateTime.UtcNow);
        _trabajadores.ListaTrabajadores.Add(eliminado);
        _trabajadores.ListaTrabajadores.Add(anonimizado);
        var lector = new LectorFalso([
            Fila(Guid.NewGuid(), true, Guid.NewGuid(), null, eliminado.Id),
            Fila(Guid.NewGuid(), true, Guid.NewGuid(), null, anonimizado.Id),
            Fila(Guid.NewGuid(), true, Guid.NewGuid(), null, Guid.NewGuid()),
        ]);

        (await Handler(lector).Handle(new ObtenerCarnesTecQuery(), default)).Should().BeEmpty();
        _firmante.Firmadas.Should().BeEmpty("sin Trabajador propio no se firma nada");
    }

    [Fact]
    public async Task Sin_ParticipanteTec_o_sin_ser_Administrador_no_se_lee_ni_se_firma_nada()
    {
        var lector = new LectorFalso([Fila(Guid.NewGuid(), true, Guid.NewGuid(), null)]);

        (await Handler(lector, puerta: new PuertaQueNiega()).Handle(new ObtenerCarnesTecQuery(), default)).Should().BeEmpty();
        (await Handler(lector, rol: "GestorCae").Handle(new ObtenerCarnesTecQuery(), default)).Should().BeEmpty();

        var consulta = new ObtenerCarnesTecQuery(AvisarSinPermiso: true);
        await Assert.ThrowsAsync<AccesoListadoDenegadoException>(() => Handler(lector, puerta: new PuertaQueNiega()).Handle(consulta, default));
        await Assert.ThrowsAsync<AccesoListadoDenegadoException>(() => Handler(lector, rol: "GestorCae").Handle(consulta, default));

        lector.Llamadas.Should().Be(0);
        _firmante.Firmadas.Should().BeEmpty();
        (await Handler(lector).Handle(new ObtenerCarnesTecQuery(), default)).Should().ContainSingle("control: el Administrador sí lo ve");
        (await Handler(lector).Handle(consulta with { FirmarQr = false }, default)).Should().ContainSingle();
        (await Handler(lector).Handle(consulta, default)).Should().ContainSingle();
    }
}
