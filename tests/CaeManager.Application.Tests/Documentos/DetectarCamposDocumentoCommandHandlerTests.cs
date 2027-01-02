using CaeManager.Application.Common;
using CaeManager.Application.Cumplimiento;
using CaeManager.Application.Documentos.Commands.DetectarCamposDocumento;
using CaeManager.Application.DocumentosIa;
using CaeManager.Application.DocumentosIa.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Plataforma;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Application.Tests.Documentos;

/// <summary>
/// Cubre el kill switch de P0-4 (Project-Hydra-Negocio/MATURITY_REVIEW.md) y el
/// Nivel 0 (DEC-33/REC-035, instrucción de tratamiento IA por Tenant
/// propietario): en cualquiera de los dos, esta detección no debe enviar
/// ningún PDF de Trabajador al proveedor de IA.
/// </summary>
public class DetectarCamposDocumentoCommandHandlerTests
{
    private static readonly Guid TenantId = Guid.NewGuid();

    [Fact]
    public async Task Con_la_opcion_desactivada_no_llama_al_router_de_ia()
    {
        // El router lanza si se invoca — si el gate fallara, este test
        // fallaría con la excepción del router, no con una aserción confusa.
        var routerQueNuncaDebeLlamarse = new RouterQueLanzaSiSeInvoca();
        var handler = new DetectarCamposDocumentoCommandHandler(
            routerQueNuncaDebeLlamarse,
            tiposDocumentoContext: null!,
            trabajadoresContext: null!,
            Options.Create(new DeteccionPreviaDocumentoOptions { Activa = false }),
            new InstruccionTratamientoIaFalsa(habilitada: true),
            new TenantActualFalso(TenantId),
            new SesionFalsa(),
            new AlcanceDatosServiceFalso());

        var resultado = await handler.Handle(
            new DetectarCamposDocumentoCommand([1, 2, 3], "reconocimiento-medico.pdf", AmbitoAplicacion.Trabajador),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.TipoDocumentoId.Should().BeNull();
        resultado.Valor.TrabajadorId.Should().BeNull();
    }

    [Fact]
    public async Task Sin_instruccion_vigente_no_llama_al_router_de_ia()
    {
        // Mismo control positivo que el test de arriba, ahora sobre el
        // Nivel 0: la opción de despliegue está ACTIVA a propósito, para que
        // solo el gate de instrucción pueda estar bloqueando la llamada.
        var routerQueNuncaDebeLlamarse = new RouterQueLanzaSiSeInvoca();
        var handler = new DetectarCamposDocumentoCommandHandler(
            routerQueNuncaDebeLlamarse,
            tiposDocumentoContext: null!,
            trabajadoresContext: null!,
            Options.Create(new DeteccionPreviaDocumentoOptions { Activa = true }),
            new InstruccionTratamientoIaFalsa(habilitada: false),
            new TenantActualFalso(TenantId),
            new SesionFalsa(),
            new AlcanceDatosServiceFalso());

        var resultado = await handler.Handle(
            new DetectarCamposDocumentoCommand([1, 2, 3], "reconocimiento-medico.pdf", AmbitoAplicacion.Trabajador),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.TipoDocumentoId.Should().BeNull();
        resultado.Valor.TrabajadorId.Should().BeNull();
    }

    /// <summary>
    /// Lo que la IA leyó del archivo llega como fecha propuesta; lo que no se
    /// pueda leer queda en null en vez de inventarse. Sin DNI ni tipo detectados
    /// el handler no toca los contextos de base de datos, por eso van a null.
    /// </summary>
    [Theory]
    [InlineData("2026-03-01")]
    [InlineData("01/03/2026")]
    [InlineData("1-3-2026")]
    public async Task Las_fechas_leidas_del_archivo_se_devuelven_como_propuesta(string leida)
    {
        var resultado = await DetectarConAsync(new Dictionary<string, string?> { ["fechaEmision"] = leida, ["fechaVencimiento"] = "2027-03-01" }, confianza: 90);

        resultado.Valor.FechaEmisionLeida.Should().Be(new DateOnly(2026, 3, 1));
        resultado.Valor.FechaVencimientoPropuesta.Should().Be(new DateOnly(2027, 3, 1));
    }

    [Theory]
    [InlineData("")]
    [InlineData("ayer")]
    [InlineData("31/02/2026")]
    public async Task Una_fecha_ilegible_o_ausente_queda_en_null_y_nunca_es_hoy(string leida)
    {
        var resultado = await DetectarConAsync(new Dictionary<string, string?> { ["fechaEmision"] = leida }, confianza: 90);

        resultado.EsExitoso.Should().BeTrue("control: la detección respondió");
        resultado.Valor.ConfianzaGeneral.Should().Be(90);
        resultado.Valor.FechaEmisionLeida.Should().BeNull();
        resultado.Valor.FechaVencimientoPropuesta.Should().BeNull();
    }

    [Theory]
    [InlineData(95, 26)]
    [InlineData(95, 2)]
    [InlineData(95, 0)]
    [InlineData(60, 2)]
    [InlineData(60, 0)]
    public async Task La_deteccion_conserva_las_paginas_sin_leer_incluso_sin_sugerencias(int confianza, int sinLeer)
    {
        var resultado = await DetectarConAsync(new() { ["fechaEmision"] = "2026-03-01" }, confianza, sinLeer);

        resultado.Valor.PaginasSinLeer.Should().Be(sinLeer);
        if (confianza == 95)
            resultado.Valor.FechaEmisionLeida.Should().Be(new DateOnly(2026, 3, 1));
        else
            resultado.Valor.FechaEmisionLeida.Should().BeNull();
    }

    [Fact]
    public async Task Con_confianza_baja_no_se_propone_ninguna_fecha()
    {
        var resultado = await DetectarConAsync(new Dictionary<string, string?> { ["fechaEmision"] = "2026-03-01" }, confianza: 60);

        resultado.Valor.ConfianzaGeneral.Should().Be(60);
        resultado.Valor.FechaEmisionLeida.Should().BeNull();
    }

    [Fact]
    public async Task En_sesion_privilegiada_no_llama_al_router_de_ia()
    {
        // Opción e instrucción activas a propósito: solo la Sesión Privilegiada puede bloquear la
        // llamada. cae_app_soporte no lee ExtraccionJson, así que el router daría 42501.
        var handler = new DetectarCamposDocumentoCommandHandler(
            new RouterQueLanzaSiSeInvoca(),
            tiposDocumentoContext: null!,
            trabajadoresContext: null!,
            Options.Create(new DeteccionPreviaDocumentoOptions { Activa = true }),
            new InstruccionTratamientoIaFalsa(habilitada: true),
            new TenantActualFalso(TenantId),
            new SesionFalsa(activa: true),
            new AlcanceDatosServiceFalso());

        var resultado = await handler.Handle(
            new DetectarCamposDocumentoCommand([1, 2, 3], "documento.pdf", AmbitoAplicacion.Trabajador),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.TipoDocumentoId.Should().BeNull();
        resultado.Valor.TrabajadorId.Should().BeNull();
    }

    /// <summary>
    /// ASVS 4.0.3 V4.2.1 / OWASP API1: un Gestor CAE con una Asignación de Cartera acotada sube el documento de un
    /// Trabajador del mismo Tenant que está fuera de su cartera. El DNI casa, pero la detección no lo propone ni sugiere
    /// alias: responde igual que ante un DNI desconocido.
    /// </summary>
    [Fact]
    public async Task Un_trabajador_fuera_de_la_cartera_del_gestor_no_se_propone_aunque_su_dni_coincida()
    {
        var empresaId = Guid.NewGuid();
        var dentro = Trabajador.DeEmpresa(empresaId, "Ana", "Dentro", DniDentro);
        var fuera = Trabajador.DeEmpresa(empresaId, "Luis", "Fuera", DniFuera);
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [dentro.Id]);

        var resultado = await DetectarTrabajadorConAsync(DniFuera, "Lucho Fuera", cartera, dentro, fuera);

        resultado.EsExitoso.Should().BeTrue("control: la detección respondió");
        resultado.Valor.ConfianzaGeneral.Should().Be(90);
        resultado.Valor.TrabajadorId.Should().BeNull();
        resultado.Valor.AliasSugerido.Should().BeNull();
    }

    /// <summary>Control positivo del de arriba: misma cartera, mismo universo; el DNI del de dentro sí se propone.</summary>
    [Fact]
    public async Task Un_trabajador_dentro_de_la_cartera_del_gestor_se_propone_con_su_alias()
    {
        var empresaId = Guid.NewGuid();
        var dentro = Trabajador.DeEmpresa(empresaId, "Ana", "Dentro", DniDentro);
        var fuera = Trabajador.DeEmpresa(empresaId, "Luis", "Fuera", DniFuera);
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [dentro.Id]);

        var resultado = await DetectarTrabajadorConAsync(DniDentro, "Anita Dentro", cartera, dentro, fuera);

        resultado.Valor.TrabajadorId.Should().Be(dentro.Id);
        resultado.Valor.AliasSugerido.Should().Be("Anita Dentro");
    }

    [Fact]
    public async Task Con_la_cartera_vacia_no_se_propone_a_nadie()
    {
        var dentro = Trabajador.DeEmpresa(Guid.NewGuid(), "Ana", "Dentro", DniDentro);
        var sinCartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: []);

        var resultado = await DetectarTrabajadorConAsync(DniDentro, "Ana Dentro", sinCartera, dentro);

        resultado.Valor.TrabajadorId.Should().BeNull();
    }

    [Fact]
    public async Task Sin_restriccion_de_cartera_se_propone_cualquier_trabajador_del_tenant()
    {
        var fuera = Trabajador.DeEmpresa(Guid.NewGuid(), "Luis", "Fuera", DniFuera);

        var resultado = await DetectarTrabajadorConAsync(DniFuera, "Luis Fuera", new AlcanceDatosServiceFalso(), fuera);

        resultado.Valor.TrabajadorId.Should().Be(fuera.Id);
        resultado.Valor.AliasSugerido.Should().BeNull();
    }

    private const string DniDentro = "77189989B";
    private const string DniFuera = "12345678Z";

    private static Task<Result<DeteccionCamposDocumentoDto>> DetectarTrabajadorConAsync(
        string dniLeido, string nombreLeido, IAlcanceDatosService alcance, params Trabajador[] trabajadores)
    {
        var campos = new Dictionary<string, string?> { ["documentoIdentidadTrabajador"] = dniLeido, ["nombreTrabajador"] = nombreLeido };
        var extraccion = new ExtraccionEstructuradaDto(TipoDetectado: null, campos, ConfianzaGeneral: 90, NotasValidacion: null);
        var handler = new DetectarCamposDocumentoCommandHandler(
            new RouterQueDevuelve(Result.Exito(extraccion)),
            tiposDocumentoContext: null!,
            new TrabajadoresEnMemoria(trabajadores),
            Options.Create(new DeteccionPreviaDocumentoOptions { Activa = true }),
            new InstruccionTratamientoIaFalsa(habilitada: true),
            new TenantActualFalso(TenantId),
            new SesionFalsa(),
            alcance);

        return handler.Handle(new DetectarCamposDocumentoCommand([1, 2, 3], "documento.pdf", AmbitoAplicacion.Trabajador), CancellationToken.None);
    }

    private sealed class TrabajadoresEnMemoria(Trabajador[] trabajadores) : ITrabajadoresQueryContext
    {
        public IQueryable<Trabajador> Trabajadores => new TestAsyncQueryable<Trabajador>(trabajadores.AsQueryable());
        public IQueryable<DeteccionTrabajador> DeteccionesTrabajador => throw new NotSupportedException();
    }

    private static Task<Result<DeteccionCamposDocumentoDto>> DetectarConAsync(
        Dictionary<string, string?> campos, int confianza, int paginasSinLeer = 0)
    {
        var extraccion = new ExtraccionEstructuradaDto(TipoDetectado: null, campos, confianza, NotasValidacion: null,
            PaginasSinLeer: paginasSinLeer);
        var handler = new DetectarCamposDocumentoCommandHandler(
            new RouterQueDevuelve(Result.Exito(extraccion)),
            tiposDocumentoContext: null!,
            trabajadoresContext: null!,
            Options.Create(new DeteccionPreviaDocumentoOptions { Activa = true }),
            new InstruccionTratamientoIaFalsa(habilitada: true),
            new TenantActualFalso(TenantId),
            new SesionFalsa(),
            new AlcanceDatosServiceFalso());

        return handler.Handle(new DetectarCamposDocumentoCommand([1, 2, 3], "documento.pdf", AmbitoAplicacion.Trabajador), CancellationToken.None);
    }

    private sealed class RouterQueDevuelve(Result<ExtraccionEstructuradaDto> resultado) : IDocumentAIRouterService
    {
        public Task<Result<ExtraccionEstructuradaDto>> ProcesarAsync(
            byte[] contenido, string nombreArchivo, string tipoEsperado, Guid? documentoId = null, CancellationToken cancellationToken = default, bool usarCache = true) =>
            Task.FromResult(resultado);
    }

    private sealed class RouterQueLanzaSiSeInvoca : IDocumentAIRouterService
    {
        public Task<Result<ExtraccionEstructuradaDto>> ProcesarAsync(
            byte[] contenido, string nombreArchivo, string tipoEsperado, Guid? documentoId = null, CancellationToken cancellationToken = default, bool usarCache = true) =>
            throw new InvalidOperationException(
                "El gate de DeteccionPreviaDocumentoOptions.Activa=false / Nivel 0 debía impedir esta llamada.");
    }

    private sealed class InstruccionTratamientoIaFalsa(bool habilitada) : IInstruccionTratamientoIaService
    {
        public Task<bool> EstaHabilitadaAsync(Guid tenantId, CancellationToken cancellationToken = default) => Task.FromResult(habilitada);
    }

    private sealed class TenantActualFalso(Guid? tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }

    private sealed class SesionFalsa(bool activa = false) : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            RevalidarAsync(cancellationToken);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(
                activa ? new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), CapacidadPrivilegio.Impersonacion, null) : null);
    }
}
