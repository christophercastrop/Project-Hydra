using System.Security.Claims;
using Bunit;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresaPorId;
using CaeManager.Application.Inbound.AccesoFisico.Credenciales;
using CaeManager.Application.Inbound.CatalogoBase.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.DecidirAsignacionTrabajador;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerActividadContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CambiarSuspensionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CerrarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CrearContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.DarDeAltaEmpresaContratista;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.EliminarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.FijarCondicionesContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.InvitarAlAltaTec;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.VincularTenantContratista;
using CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.QueSeLePedira;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.CentrosInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.CotejarCifEmpresaContratista;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerEmpresasContratistas;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerEstadoInvitacionAltaTec;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratoAccesoPorId;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosReferenciaVinculo;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerRequisitosNoAplicaContrato;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerRespaldosNoAplicaContrato;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerTiposDocumentoParaIncluir;
using CaeManager.Application.Tenants.Queries.ObtenerPerfilVocabularioActual;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Inbound;
using CaeManager.Web.Features.Inbound.ContratosAcceso;
using CaeManager.Web.Features.Inbound.Configuracion.Components;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Components;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Pages;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Servicios;
using PastillaFiltroBuscable = CaeManager.Web.Features.Inbound.Validacion.Components.PastillaFiltroBuscable;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Tests;

/// <summary>
/// Pantallas de contratos de acceso de Inbound (listado, detalle y alta): rótulos, acciones, estados vacíos y lo que queda
/// como «Próximamente» sin backend. Los datos de aquí son de prueba: en runtime la pantalla solo enseña lo que devuelven las
/// Queries (o «—» donde aún no hay backend), nunca cifras inventadas.
/// </summary>
public partial class ContratosAccesoPantallasTests : BunitContext
{
    private static readonly Guid ContratoId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid CentroId = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
    private static readonly Guid CentroSurId = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
    private static readonly Guid EmpresaId = Guid.Parse("cccccccc-0000-0000-0000-000000000001");
    private static readonly Guid EmpresaNuevaId = Guid.Parse("cccccccc-0000-0000-0000-000000000002");
    private static readonly Guid ClienteId = Guid.Parse("dddddddd-0000-0000-0000-000000000001");
    private static readonly Guid VersionContrato = Guid.Parse("eeeeeeee-0000-0000-0000-000000000001");

    public ContratosAccesoPantallasTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        this.ConRolDeEscritura();
    }

    [Theory]
    [InlineData("es-ES", 1, 10, "Empieza en 1 día")]
    [InlineData("es-ES", 2, 10, "Empieza en 2 días")]
    [InlineData("es-ES", 0, 1, "Vence en 1 día")]
    [InlineData("es-ES", 0, 2, "Vence en 2 días")]
    [InlineData("es-ES", -1, 0, "Termina hoy")]
    [InlineData("ca-ES", 1, 10, "Comença en 1 dia")]
    [InlineData("ca-ES", 2, 10, "Comença en 2 dies")]
    [InlineData("ca-ES", 0, 1, "Venç en 1 dia")]
    [InlineData("ca-ES", 0, 2, "Venç en 2 dies")]
    [InlineData("ca-ES", -1, 0, "Acaba avui")]
    public void La_vigencia_distingue_un_dia_varios_y_el_fin_de_hoy(string cultura, int inicio, int fin, string esperado)
    {
        using var _ = new CulturaTemporal(cultura);
        var textos = Services.GetRequiredService<IStringLocalizer<TextosContratosAcceso>>();
        var hoy = new DateOnly(2026, 12, 14);
        var contrato = new ContratoAccesoVista(EstadoContratoAcceso.Activo, hoy.AddDays(inicio), hoy.AddDays(fin), null);

        ContratoAccesoUi.Vigencia(contrato, hoy, textos).Should().Be(esperado);
    }

    private static ContratoAccesoDto Contrato(
        EstadoContratoAcceso estado = EstadoContratoAcceso.Activo, DateOnly? fin = null, Guid? id = null, DateOnly? inicio = null, bool vinculado = true) =>
        new(id ?? ContratoId, ClienteId, CentroId, EmpresaId, inicio ?? new DateOnly(2020, 1, 1), fin, null, true, true, null,
            VersionContrato, estado, TipoContratoAcceso.Recurrente, PropiaActividadContrato.Si, 1, 10, null, "Cupo acordado", [], vinculado);

    private sealed class MediadorDePrueba : IMediator
    {
        public Func<InformeCumplimientoInboundDto?> LeerInforme { get; set; } = () => null;
        public IReadOnlyList<ContratoAccesoDto> Contratos { get; set; } = [];
        public IReadOnlyList<ContratoAccesoDto> ContratosProximosAVencer { get; init; } = [];
        public Func<Guid, Task<ContratoAccesoDto?>>? LeerContratoAsync { get; init; }
        public Func<Guid, Task<EstadoInvitacionAltaTecDto?>> LeerInvitacionAsync { get; set; } =
            _ => Task.FromResult<EstadoInvitacionAltaTecDto?>(null);
        public Func<InvitarAlAltaTecCommand, Task<Result>> InvitarAsync { get; set; } = _ => Task.FromResult(Result.Exito());
        public IReadOnlyList<AsignacionContratoAccesoDto>? Asignaciones { get; set; } = [];
        public Func<Task<IReadOnlyList<AsignacionContratoAccesoDto>?>>? LeerAsignacionesAsync { get; set; }
        public CredencialesContratoDto Credenciales { get; set; } = new(true, DateTime.UnixEpoch, []);
        public Func<DecidirAsignacionTrabajadorCommand, Task<Result<ResultadoDecisionAsignacionTrabajador>>>? DecidirAsync { get; set; }

        public bool PuedeVerHistorial { get; init; }
        public bool FallaLaLista { get; init; }
        public bool FallaLaActividad { get; init; }
        public Dictionary<Guid, int> Confirmadas { get; init; } = [];
        public bool NucleoSinAmbitoInbound { get; init; }

        /// <summary>Lo que devuelve el selector del paso 1 del alta: por defecto, una Empresa contratista.</summary>
        public IReadOnlyList<EmpresaContratistaOpcionDto> EmpresasContratistas { get; init; } =
            [new EmpresaContratistaOpcionDto(EmpresaId, "Montajes Moncayo S.L.", "B12345674")];

        /// <summary>Lo que responde el alta de una Empresa contratista: por defecto, una Empresa nueva.</summary>
        public Result<EmpresaContratistaDadaDeAlta> RespuestaAltaEmpresa { get; init; } =
            Result.Exito(new EmpresaContratistaDadaDeAlta(EmpresaNuevaId, "Andamios Aragón S.L.", "B10380186", Reutilizada: false));

        /// <summary>Si se fija, el alta de una Empresa contratista no responde hasta que se complete: para ver el cajón con el alta en curso.</summary>
        public TaskCompletionSource? EsperaAltaEmpresa { get; init; }

        /// <summary>Lo que responde el cotejo de CIF por cada CIF: por defecto, sin coincidencia.</summary>
        public Func<string, Result<CotejoCifEmpresaContratistaDto>> RespuestaCotejo { get; init; } =
            _ => Result.Exito(CotejoCifEmpresaContratistaDto.SinCoincidencia);

        /// <summary>Si se fija, el cotejo de ese CIF no responde hasta que se complete: para cambiar el CIF con el cotejo en vuelo.</summary>
        public (string Cif, TaskCompletionSource Espera)? EsperaCotejo { get; init; }

        /// <summary>Lo que responden VincularTenantContratistaCommand y VincularComoEnContratoCommand: por defecto, vinculado.</summary>
        public Result RespuestaVinculo { get; set; } = Result.Exito();
        public string CifEmpresaContratista { get; set; } = "B12345674";
        public bool FallanLosNombres { get; set; }

        /// <summary>Nombres propios de un contrato, cuando el test necesita varios Centros o Empresas contratistas.</summary>
        public Dictionary<Guid, DatosFilaContratoAccesoDto> NombresPorContrato { get; } = [];

        /// <summary>Si se fija, la lectura de la página (con sus identificadores) no responde hasta que se complete.</summary>
        public TaskCompletionSource? EsperaPagina { get; set; }

        /// <summary>El contrato de referencia del atajo: por defecto, ninguno (se vincula por CIF).</summary>
        public ContratoReferenciaVinculoDto? Referencia { get; set; }

        /// <summary>Si se fija, el vínculo no responde hasta que se complete: para ver el diálogo mientras busca.</summary>
        public TaskCompletionSource? EsperaVinculo { get; init; }

        /// <summary>Se ejecuta cuando un vínculo sale bien: el contrato que se lea después ya viene vinculado.</summary>
        public Action? AlVincular { get; set; }

        /// <summary>Lo que responde FijarCondicionesContratoAccesoCommand: por defecto, fijadas.</summary>
        public Func<FijarCondicionesContratoAccesoCommand, Result> RespuestaCondiciones { get; init; } = _ => Result.Exito();
        /// <summary>Lo que responde CrearContratoAccesoCommand: por defecto, el contrato creado. Puede lanzar, como el pipeline.</summary>
        public Func<CrearContratoAccesoCommand, Result<Guid>> RespuestaCrear { get; init; } = _ => Result.Exito(ContratoId);
        public Result<int> RespuestaAgrupada { get; init; } = Result.Exito(2);
        /// <summary>Lo que responde CambiarSuspensionContratoAccesoCommand: por defecto, hecho. Puede lanzar, como el pipeline.</summary>
        public Func<CambiarSuspensionContratoAccesoCommand, Task<Result>> CambiarSuspensionAsync { get; init; } = _ => Task.FromResult(Result.Exito());
        /// <summary>Lo que responde EliminarContratoAccesoCommand. Sin fijar, la petición no está prevista y falla.</summary>
        public Func<Result>? RespuestaEliminar { get; set; }
        public bool ConfirmacionAltaIncierta { get; init; }
        public IReadOnlyList<CentroParaAltaContratoAccesoDto> CentrosAlta { get; init; } =
            [new(CentroId, "Planta Zaragoza Norte", ClienteId, "Logística Delta Sur S.A.")];
        /// <summary>Lo que se pedirá en cada Centro (paso 3 del alta): por defecto, nada configurado. Puede lanzar.</summary>
        public Func<ObtenerQueSeLePediraInboundQuery, Result<QueSeLePediraInboundDto>> RespuestaRequisitos { get; set; } =
            _ => Result.Exito(new QueSeLePediraInboundDto(CentroId, ClienteId, null, null, [], []));
        public IReadOnlyList<TipoDocumentoParaIncluirDto> TiposParaIncluir { get; init; } = [];
        public Func<RequisitosNoAplicaContratoDto?>? RequisitosFicha { get; init; }
        public bool PuedeGestionarRequisitos { get; init; } = true;
        public ListaSegura<object> Enviadas { get; } = [];

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            // Antes de ceder el hilo: quien espera por Enviadas no depende de un repintado posterior.
            Enviadas.Add(request);
            await Task.Yield();
            if (request is DarDeAltaEmpresaContratistaCommand && EsperaAltaEmpresa is { } espera)
                await espera.Task;
            if (request is VincularTenantContratistaCommand or VincularComoEnContratoCommand && EsperaVinculo is { } esperaVinculo)
                await esperaVinculo.Task;
            if (request is VincularTenantContratistaCommand or VincularComoEnContratoCommand && RespuestaVinculo.EsExitoso)
                AlVincular?.Invoke();
            if (request is CotejarCifEmpresaContratistaQuery cotejo && EsperaCotejo is { } enVuelo && enVuelo.Cif == cotejo.Cif)
                await enVuelo.Espera.Task;
            if (request is ObtenerContratosAccesoQuery { IdsPagina: not null } && EsperaPagina is { } esperaPagina)
                await esperaPagina.Task;
            return (TResponse)(request switch
            {
                CotejarCifEmpresaContratistaQuery q => RespuestaCotejo(q.Cif),
                ObtenerInformeCumplimientoInboundQuery => LeerInforme()!,
                ObtenerContratosAccesoQuery when FallaLaLista => throw new InvalidOperationException("sin lista"),
                ObtenerContratosAccesoQuery { SoloProximosAVencer: true } => (object)ContratosProximosAVencer,
                ObtenerContratosAccesoQuery => (object)Contratos,
                ObtenerActividadContratosAccesoQuery when FallaLaActividad => throw new InvalidOperationException("sin actividad"),
                ObtenerActividadContratosAccesoQuery => Confirmadas,
                ObtenerContratoAccesoPorIdQuery q when LeerContratoAsync is { } leer => (await leer(q.Id))!,
                ObtenerContratoAccesoPorIdQuery q => Contratos.FirstOrDefault(c => c.Id == q.Id)!,
                PuedeConsultarHistorialContratoQuery => PuedeVerHistorial,
                ObtenerCatalogoBaseQuery => new CatalogoBaseDto([new(Guid.NewGuid(), "montaje", "Montaje", [])], []),
                ObtenerRequisitosNoAplicaContratoQuery when RequisitosFicha is { } leerFicha => leerFicha()!,
                ObtenerRequisitosNoAplicaContratoQuery q => new RequisitosNoAplicaContratoDto(q.ContratoAccesoId, false, DiaDeNegocio.Hoy(),
                    [new(Guid.NewGuid(), Guid.NewGuid(), TipoPlantillaRequisitos.DeCentro, Guid.NewGuid(), "Seguro",
                        EntidadRequisito.Empresa, TiposContratacion.Todos, OrigenRequisito.Convenio, NivelExigencia.N2, true, true, [])]),
                ObtenerRespaldosNoAplicaContratoQuery => PuedeGestionarRequisitos ? Array.Empty<RespaldoNoAplicaDto>() : null!,
                ObtenerEstadoInvitacionAltaTecQuery q => (await LeerInvitacionAsync(q.ContratoAccesoId))!,
                InvitarAlAltaTecCommand c => await InvitarAsync(c),
                ObtenerAsignacionesContratoAccesoQuery when LeerAsignacionesAsync is { } cargar => (await cargar())!,
                ObtenerAsignacionesContratoAccesoQuery => Asignaciones!,
                ObtenerCredencialesContratoAccesoQuery => Credenciales,
                DecidirAsignacionTrabajadorCommand c when DecidirAsync is { } decidir => await decidir(c),
                ObtenerDatosDeFilasContratoAccesoQuery when FallanLosNombres => throw new InvalidOperationException("sin nombres"),
                ObtenerDatosDeFilasContratoAccesoQuery q => q.ContratoIds.Select(id => NombresPorContrato.GetValueOrDefault(id)
                    ?? new DatosFilaContratoAccesoDto(
                        id, "Montajes Moncayo S.L.", CifEmpresaContratista, id == Referencia?.Id ? "Nave de referencia" : "Planta Zaragoza Norte",
                        "Logística Delta Sur S.A.")).ToList(),
                ObtenerCentrosParaSelectorQuery when NucleoSinAmbitoInbound => Array.Empty<CentroSelectorDto>(),
                ObtenerCentrosParaSelectorQuery => new[] { new CentroSelectorDto(CentroId, "Planta Zaragoza Norte", "Logística Delta Sur S.A.", "Logística Delta Sur S.A.", ClienteId) },
                ObtenerCentrosParaAltaContratoAccesoQuery => CentrosAlta,
                ObtenerQueSeLePediraInboundQuery q => RespuestaRequisitos(q),
                ObtenerTiposDocumentoParaIncluirQuery => PuedeGestionarRequisitos ? TiposParaIncluir : null!,
                ObtenerEmpresaPorIdQuery when NucleoSinAmbitoInbound => null!,
                ObtenerPerfilVocabularioActualQuery => PerfilVocabularioTenant.Consultora,
                CerrarContratoAccesoCommand => Result.Exito(),
                EliminarContratoAccesoCommand when RespuestaEliminar is { } eliminar => eliminar(),
                CambiarSuspensionContratoAccesoCommand c => await CambiarSuspensionAsync(c),
                VincularTenantContratistaCommand or VincularComoEnContratoCommand => RespuestaVinculo,
                ObtenerContratosReferenciaVinculoQuery => Referencia!,
                FijarCondicionesContratoAccesoCommand c => RespuestaCondiciones(c),
                ObtenerEmpresasContratistasQuery => EmpresasContratistas,
                DarDeAltaEmpresaContratistaCommand => RespuestaAltaEmpresa,
                CrearContratoAccesoCommand or CrearContratosAccesoCommand when ConfirmacionAltaIncierta =>
                    throw new ConfirmacionDeComandoInciertaException(new TimeoutException()),
                CrearContratoAccesoCommand c => RespuestaCrear(c),
                CrearContratosAccesoCommand => RespuestaAgrupada,
                _ => throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}."),
            });
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            Task.CompletedTask;

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => Task.FromResult<object?>(null);

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    private MediadorDePrueba Preparar(params ContratoAccesoDto[] contratos) => Preparar(falla: false, contratos);

    private MediadorDePrueba Preparar(bool falla, params ContratoAccesoDto[] contratos) =>
        Preparar(new MediadorDePrueba { Contratos = contratos, FallaLaLista = falla });

    private MediadorDePrueba Preparar(MediadorDePrueba mediador)
    {
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<ToastService>();
        Services.AddSingleton(TimeProvider.System);
        Services.AddScoped<ContextWorkspaceService>();
        foreach (var panel in InboundServicios.Registrar(new ServiceCollection()).Where(d => d.ServiceType == typeof(PanelDeWorkspace)))
            Services.Add(panel);
        Services.AddScoped<ITenantActual>(_ => new SeleccionEmpresaGestionadaDePrueba());
        Services.AddScoped<ICurrentUserService, UsuarioActualFalso>();
        Services.AddScoped<ResolutorContratosAcceso>();
        Services.AddSingleton<ILineaInboundVigente>(new LineaContratosDePrueba());
        Services.AddSingleton<AntiforgeryStateProvider>(new AntiforgeryFalso());
        Services.AddScoped<IActividadDeContratoAcceso, ActividadDeContratoAccesoConBackend>();
        return mediador;
    }

    // Las pantallas cargan en el ciclo de vida (sin prerender): se espera a que desaparezca el esqueleto.
    private IRenderedComponent<T> Cargada<T>(IRenderedComponent<T> cut) where T : IComponent
    {
        cut.WaitForState(() => !cut.Markup.Contains("esqueleto-lista"), TimeSpan.FromSeconds(5));
        return cut;
    }

    private sealed class AntiforgeryFalso : AntiforgeryStateProvider
    {
        public override AntiforgeryRequestToken? GetAntiforgeryToken() => null;
    }

    private sealed class UsuarioActualFalso : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("Administrador");
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    // ------------------------------------------------------------ Listado (tarjeta 13)

    [Fact]
    public void La_cobertura_del_Gestor_CAE_deja_el_listado_y_la_ficha_del_Administrador_sin_acciones_de_configuracion()
    {
        Preparar(Contrato(fin: new DateOnly(2099, 12, 31)));
        Services.AddSingleton<ILineaInboundVigente>(new LineaContratosDePrueba(retirada: true));
        var lista = Cargada(Render<ContratosAccesoLista>());
        lista.FindAll("tbody tr").Should().ContainSingle();
        lista.Markup.Should().NotContain("Dar de alta contrato");
        var ficha = Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));
        ficha.FindAll("[data-pieza=vinculo-contrato]").Should().ContainSingle();
        ficha.FindAll("button").Select(b => b.TextContent.Trim())
            .Should().NotContain("Renovar").And.NotContain("Editar").And.NotContain("Finalizar");
    }

    [Fact]
    public void El_listado_del_general_muestra_el_periodo_comun_incluso_con_una_unica_fila_acotada()
    {
        var contrato = GeneralDeDosEmpresas().Item1 with
        {
            FechaInicio = new DateOnly(2026, 1, 1),
            InicioGeneralSiAcotado = new DateOnly(2025, 1, 1),
            FinGeneralSiAcotado = new DateOnly(2100, 12, 30)
        };
        Preparar(contrato);
        var fila = Cargada(Render<ContratosAccesoLista>()).Find("tbody tr");
        fila.TextContent.Should().Contain("2025").And.Contain("2100").And.NotContain("2099");
    }

    [Fact]
    public void El_listado_enseña_una_fila_por_contrato_con_su_Centro_su_Empresa_contratista_su_limite_y_su_ficha()
    {
        Preparar(Contrato(fin: new DateOnly(2099, 12, 31)));

        var cut = Cargada(Render<ContratosAccesoLista>());

        cut.Markup.Should().Contain("Contratos de acceso");
        var fila = cut.FindAll("tbody tr").Should().ContainSingle().Subject;
        fila.QuerySelector("button.enlace-nombre-fila")!.TextContent.Trim().Should().Be("Contrato recurrente", "sin nombre propio se nombra por su tipo");
        fila.TextContent.Should().Contain("Planta Zaragoza Norte").And.Contain("Montajes Moncayo S.L.").And.Contain("B12345674")
            .And.Contain("10 por Empresa contratista").And.Contain("Activo");
        fila.QuerySelector("td.cac-col-ficha a")!.GetAttribute("href").Should().Be($"/inbound/contratos/{ContratoId}");
        cut.FindAll("button.boton-primario").Should().ContainSingle("un solo botón primario por cabecera")
            .Which.TextContent.Trim().Should().Be("Dar de alta contrato");
    }

    [Fact]
    public void El_nombre_propio_del_contrato_manda_sobre_el_de_su_tipo()
    {
        Preparar(Contrato() with { Nombre = "Mantenimiento anual" });

        var cut = Cargada(Render<ContratosAccesoLista>());

        cut.Find("button.enlace-nombre-fila").TextContent.Trim().Should().Be("Mantenimiento anual");
    }

    private (ContratoAccesoDto Primero, ContratoAccesoDto Segundo) GeneralDeDosEmpresas(bool segundaVinculada = true)
    {
        var primero = Contrato(fin: new DateOnly(2099, 12, 31)) with { ContratoGeneralId = ContratoId };
        var segundo = Contrato(fin: new DateOnly(2099, 12, 31), id: Guid.NewGuid(), vinculado: segundaVinculada)
            with
        { ContratoGeneralId = ContratoId, EmpresaContratistaId = EmpresaNuevaId };
        return (primero, segundo);
    }

    private static DatosFilaContratoAccesoDto NombresDeAndamios(Guid contratoId) =>
        new(contratoId, "Andamios Aragón S.L.", "B10380186", "Planta Zaragoza Norte", "Logística Delta Sur S.A.");

    /// <summary>La fila enseña el estado del conjunto; el de una Empresa contratista en otro no se pierde.</summary>
    [Fact]
    public void Un_contrato_general_avisa_de_la_Empresa_contratista_que_esta_en_otro_estado()
    {
        var (primero, segundo) = GeneralDeDosEmpresas();
        var mediador = Preparar(primero, segundo with { Estado = EstadoContratoAcceso.Suspendido });
        mediador.NombresPorContrato[segundo.Id] = NombresDeAndamios(segundo.Id);

        var cut = Cargada(Render<ContratosAccesoLista>());

        cut.Find("tbody tr td.col-estado").TextContent.Should().Contain("Activo").And.Contain("1 suspendida");
        cut.FindAll("[data-pieza=estado-correcto]").Should().BeEmpty("hay algo que atender");
        var franja = cut.FindComponent<FranjaEstado>().Instance;
        franja.TotalTodos.Should().Be(1, "es un solo contrato aunque cuente en dos estados");
        franja.Recuentos.Should().BeEquivalentTo(new Dictionary<string, int> { ["Activo"] = 1, ["Suspendido"] = 1 });
        cut.InvokeAsync(() => franja.ValorChanged.InvokeAsync(nameof(EstadoContratoAcceso.Suspendido)));
        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().ContainSingle("se encuentra por el estado de cualquiera de ellas"));
        cut.InvokeAsync(() => franja.ValorChanged.InvokeAsync(nameof(EstadoContratoAcceso.PendienteDeConfirmar)));
        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().BeEmpty());
    }

    /// <summary>
    /// Junto al menú y al panel de Configuración no caben las seis columnas a 1024 px: cada fila pasa a ser una ficha según el
    /// ancho del hueco, con el estado y el botón a la vista. bUnit no aplica CSS: se comprueba que la regla existe.
    /// </summary>
    [Fact]
    public void Sin_sitio_para_las_columnas_cada_contrato_es_una_ficha_con_el_estado_y_el_boton_a_la_vista()
    {
        var directorio = new DirectoryInfo(AppContext.BaseDirectory);
        while (directorio is not null && !File.Exists(Path.Combine(directorio.FullName, "CaeManager.slnx")))
            directorio = directorio.Parent;
        directorio.Should().NotBeNull("hay que encontrar la raíz del repositorio para leer el CSS");
        var css = File.ReadAllText(Path.Combine(directorio!.FullName, "src", "CaeManager.Web", "Features", "Inbound", "ContratosAcceso", "Pages",
            "ContratosAccesoLista.razor.css"));

        css.Should().Contain(".cac-marco { container-type: inline-size; }")
            .And.Contain(".lista-design.lista-design .tarjeta-listado-contenido > .cac-marco { min-width: 0; }", "si no, manda el mínimo de 860 px")
            .And.NotContain("overflow-x: auto", "nada queda fuera a la espera de desplazar");
        var inicio = css.IndexOf("@container (max-width: 739px) {", StringComparison.Ordinal);
        inicio.Should().BeGreaterThanOrEqualTo(0, "se decide por el hueco, no por la ventana");
        css[inicio..].Should().Contain("display: grid")
            .And.Contain("td.cac-col-ficha { grid-column: 2; grid-row: 1;")
            .And.Contain("td.col-estado { grid-row: 2;")
            .And.Contain("content: attr(data-rotulo)");

        Preparar(GeneralDeDosEmpresas().Item1);
        Cargada(Render<ContratosAccesoLista>()).Find("tbody td[data-rotulo]").GetAttribute("data-rotulo")
            .Should().Be("Límite de Trabajadores", "la ficha no tiene cabecera de columna");
    }

    [Fact]
    public async Task Un_contrato_general_es_una_sola_fila_con_todas_sus_Empresas_contratistas()
    {
        var (primero, segundo) = GeneralDeDosEmpresas(segundaVinculada: false);
        var mediador = Preparar(primero, segundo);
        mediador.NombresPorContrato[segundo.Id] = NombresDeAndamios(segundo.Id);

        var cut = Cargada(Render<ContratosAccesoLista>());

        var fila = cut.FindAll("tbody tr").Should().ContainSingle().Subject;
        fila.GetAttribute("data-contrato").Should().Be(ContratoId.ToString());
        fila.QuerySelector("button.enlace-nombre-fila")!.TextContent.Trim().Should().Be("Contrato recurrente");
        fila.TextContent.Should().Contain("Contrato general · Planta Zaragoza Norte").And.Contain("2 Empresas contratistas").And.Contain("Montajes Moncayo S.L.").And.Contain("Andamios Aragón S.L.")
            .And.Contain("1 Empresa contratista sin vincular");
        cut.FindComponent<CabeceraListado>().Instance.Contador.Should().Be(1, "se cuentan contratos, no Empresas contratistas");

        // Se encuentra por cualquiera de sus Empresas contratistas, no solo por la principal.
        var filtro = cut.FindComponents<PastillaFiltroBuscable>().First().Instance;
        await cut.InvokeAsync(() => filtro.ValorChanged.InvokeAsync(EmpresaNuevaId.ToString()));
        cut.FindAll("tbody tr").Should().ContainSingle();
    }

    [Fact]
    public void El_listado_con_papel_Inbound_muestra_los_nombres_aunque_el_Nucleo_no_los_devuelva()
    {
        var mediador = Preparar(new MediadorDePrueba { Contratos = [Contrato()], NucleoSinAmbitoInbound = true });

        var cut = Cargada(Render<ContratosAccesoLista>());

        cut.Find("tbody").TextContent.Should().Contain("Montajes Moncayo S.L.").And.Contain("Planta Zaragoza Norte").And.Contain("B12345674");
        mediador.Enviadas.OfType<ObtenerDatosDeFilasContratoAccesoQuery>().Should()
            .ContainSingle().Which.ContratoIds.Should().Equal(ContratoId);
    }

    [Fact]
    public void El_listado_enseña_solo_los_limites_que_tiene_el_contrato_y_no_pide_actividad()
    {
        var sinLimite = Guid.NewGuid();
        var mediador = Preparar(
            Contrato() with { CupoTrabajadoresSubcontratista = 4 },
            Contrato(id: sinLimite) with { CupoTrabajadores = null, MotivoCupo = null });

        var cut = Cargada(Render<ContratosAccesoLista>());

        cut.Find($"tr[data-contrato='{ContratoId}']").TextContent.Should().Contain("10 por Empresa contratista").And.Contain("4 por subcontratista");
        cut.Find($"tr[data-contrato='{sinLimite}']").TextContent.Should().Contain("Sin límite").And.NotContain("por Empresa contratista");
        mediador.Enviadas.OfType<ObtenerActividadContratosAccesoQuery>().Should().BeEmpty("la fila ya no enseña confirmados ni pendientes");
    }

    [Fact]
    public void Sin_contratos_el_listado_invita_a_dar_de_alta_el_primero()
    {
        Preparar();

        var cut = Cargada(Render<ContratosAccesoLista>());

        cut.Markup.Should().Contain("Aún no hay contratos de acceso");
        cut.Markup.Should().NotContain("coincide con los filtros");
    }

    [Fact]
    public async Task Con_un_filtro_sin_resultados_no_invita_a_crear_el_primero()
    {
        Preparar(Contrato(fin: new DateOnly(2099, 12, 31)));
        var cut = Cargada(Render<ContratosAccesoLista>());

        await cut.Find("input[data-filtro-pantalla]").InputAsync(new ChangeEventArgs { Value = "no existe" });
        await cut.Find("input[data-filtro-pantalla]").BlurAsync(new FocusEventArgs());

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Ningún resultado con estos filtros"), TimeSpan.FromSeconds(5));
        cut.Markup.Should().NotContain("Aún no hay contratos de acceso");
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Restablecer vista").ClickAsync(new MouseEventArgs());
        cut.FindAll("tbody tr").Should().ContainSingle();
    }

    [Fact]
    public void Si_la_lectura_falla_el_listado_lo_dice_y_ofrece_reintentar()
    {
        Preparar(falla: true);

        var cut = Cargada(Render<ContratosAccesoLista>());

        cut.Markup.Should().Contain("No se pudieron cargar los contratos de acceso").And.Contain("Reintentar");
    }

    [Fact]
    public void Consulta_no_ve_las_acciones_de_escritura()
    {
        this.ConRolDeEscritura(Roles.Consulta);
        Preparar(Contrato(fin: new DateOnly(2099, 12, 31)));

        var cut = Cargada(Render<ContratosAccesoLista>());

        cut.Markup.Should().Contain("Montajes Moncayo S.L.");
        cut.Markup.Should().NotContain("Dar de alta").And.NotContain("Renovar");
    }

    [Fact]
    public void El_listado_usa_la_cabecera_sin_antetitulo()
    {
        Preparar(Contrato(fin: new DateOnly(2099, 12, 31)));

        var cut = Cargada(Render<ContratosAccesoLista>());

        cut.Find("h1").TextContent.Should().Contain("Contratos de acceso");
        cut.FindAll(".cabecera-pagina-kicker").Should().BeEmpty("el grupo del menú ya está en las migas: Outbound tampoco pone antetítulo");
    }

    // ------------------------------------------------------------ Detalle (tarjeta 11)

    private IRenderedComponent<ContratoAccesoDetalle> DetalleEnSolicitudes()
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/inbound/contratos/{ContratoId}?pestana=Solicitudes");
        return Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));
    }

    [Fact]
    public void La_ficha_muestra_los_confirmados_y_deja_los_demas_indicadores_sin_dato()
    {
        Preparar(new MediadorDePrueba { Contratos = [Contrato()], Confirmadas = { [ContratoId] = 3 } });

        var cut = DetalleEnSolicitudes();

        cut.FindAll("[data-pieza=kpis-contrato] .inbound-kpi-valor").Select(e => e.TextContent.Trim())
            .Should().Equal("3", "—", "—", "—");
        var entrada = cut.FindAll("[data-pieza=kpis-contrato] .inbound-kpi")
            .Single(e => e.TextContent.Contains("Entra en el Centro"));
        entrada.QuerySelector(".inbound-secundario")!.TextContent.Trim().Should().Be("Dato no disponible");
    }

    [Fact]
    public void El_detalle_enseña_la_cabecera_los_indicadores_y_las_pestañas_como_proximamente()
    {
        Preparar(Contrato(fin: new DateOnly(2099, 12, 31)));

        var cut = DetalleEnSolicitudes();

        cut.Find("h1").TextContent.Should().Contain("Montajes Moncayo S.L.");
        cut.Find("[data-pieza=datos-contrato]").TextContent.Should().Contain("B12345674").And.Contain("Planta Zaragoza Norte").And.Contain("Recurrente");
        cut.Find("[data-pieza=kpis-contrato]").TextContent.Should().Contain("10 por Empresa contratista").And.Contain("Hasta el nivel 1");
        cut.FindAll("[role=tab]").Select(t => t.TextContent).Should().Contain(t => t.Contains("Solicitudes"))
            .And.Contain(t => t.Contains("Trabajadores")).And.Contain(t => t.Contains("Empresas")).And.Contain(t => t.Contains("Requerimientos"));
        // Trabajadores ya enseña las credenciales (tablero 3.1) y Requerimientos lee el backend (B-11) y marca «No aplica» en la
        // fila (B-16): solo Solicitudes y Empresas siguen «Próximamente».
        cut.FindAll("[data-pieza=insignia-proximamente]").Should().HaveCount(2);
        cut.FindAll("[role=tab]").Single(t => t.TextContent.Contains("Requerimientos"))
            .QuerySelector("[data-pieza=insignia-proximamente]").Should().BeNull();
        cut.Find("[role=tab][aria-selected=true]").TextContent.Should().Contain("Solicitudes");
        cut.Markup.Should().Contain("Renovar").And.Contain("Finalizar").And.Contain("Editar");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void La_ficha_solo_avisa_con_lectura_y_sin_nivel_vigente_de_Trabajador(bool leido, bool vigente)
    {
        var requisito = new RequisitoNoAplicaContratoDto(Guid.NewGuid(), Guid.NewGuid(), TipoPlantillaRequisitos.DeCentro,
            TipoPropio, "Curso", EntidadRequisito.Trabajador, TiposContratacion.Todos, OrigenRequisito.Convenio,
            NivelExigencia.N2, false, true, [])
        {
            NivelHoy = vigente ? new NivelContratoDto([], 0, false, null, null) : null,
        };
        Preparar(new MediadorDePrueba
        {
            Contratos = [Contrato()],
            RequisitosFicha = () => leido ? new RequisitosNoAplicaContratoDto(ContratoId, false, DiaDeNegocio.Hoy(), [requisito]) : null,
        });
        var cut = Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));
        cut.FindAll("[data-pieza=sin-documentos-trabajador]").Should().HaveCount(leido && !vigente ? 1 : 0);
    }

    [Theory]
    [InlineData(true, "es-ES", "Aptos hoy")]
    [InlineData(false, "ca-ES", "Aptes avui")]
    public async Task La_ficha_avisa_antes_de_abrir_Requerimientos_y_solo_ofrece_incluir_con_permiso(
        bool gestiona, string cultura, string lista)
    {
        using var _ = new CulturaTemporal(cultura);
        Preparar(new MediadorDePrueba
        {
            Contratos = [Contrato()],
            PuedeGestionarRequisitos = gestiona,
            TiposParaIncluir = [new(TipoNuevo, "Curso", AmbitoAplicacion.Trabajador, false)],
        });
        var cut = Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));
        var aviso = cut.Find("[data-pieza=sin-documentos-trabajador]");
        aviso.TextContent.Should().Contain(lista);
        if (!gestiona)
        {
            aviso.QuerySelectorAll("button, a").Should().BeEmpty();
            return;
        }

        await cut.Find("[data-pieza=sin-documentos-trabajador] button").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => cut.Find("[role=tab][aria-selected=true]").TextContent.Should().Contain("Requerimientos"));
        cut.WaitForAssertion(() => cut.FindComponent<DialogoAjusteRequisitoContrato>().Instance.Edicion.Accion
            .Should().Be(DialogoAjusteRequisitoContrato.Operacion.Incluir));
    }

    [Fact]
    public void Sin_pestaña_en_la_direccion_el_detalle_abre_Trabajadores_una_sola_vez()
    {
        var mediador = Preparar(Contrato());

        var cut = Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));

        cut.Find("[role=tab][aria-selected=true]").TextContent.Should().Contain("Trabajadores");
        mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Should().ContainSingle();
        mediador.Enviadas.OfType<ObtenerAsignacionesContratoAccesoQuery>().Should().ContainSingle();
        mediador.Enviadas.OfType<ObtenerCredencialesContratoAccesoQuery>().Should().ContainSingle();
    }

    [Theory]
    [InlineData("solicitudes", "Solicitudes")]
    [InlineData("Empresas", "Empresas")]
    [InlineData("desconocida", "Trabajadores")]
    public void El_detalle_respeta_la_pestaña_de_la_direccion_si_existe(string pestana, string esperada)
    {
        Preparar(Contrato());
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/inbound/contratos/{ContratoId}?pestana={pestana}");

        var cut = Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));

        cut.Find("[role=tab][aria-selected=true]").TextContent.Should().Contain(esperada);
        if (esperada == "Solicitudes")
            cut.Markup.Should().Contain("Aún no se muestran las solicitudes");
        if (esperada is "Solicitudes" or "Empresas")
            cut.Markup.Should().Contain(esperada == "Solicitudes" ? "para confirmarlas o rechazarlas" : "con su papel y sus Trabajadores")
                .And.NotContain("Llegará con");
    }

    private async Task<IRenderedComponent<ContratoAccesoDetalle>> AbrirDialogoDeActividadesAsync()
    {
        const string actividades = "[data-pieza=actividades-contrato]";
        const string alta = "Añadir Actividad";
        var cut = Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));
        await cut.FindAll("[role=tab]").Single(t => t.TextContent.Contains("Actividades")).ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => cut.Find(actividades).TextContent.Should().Contain(alta));
        await cut.FindAll($"{actividades} button").Single(b => b.TextContent.Trim() == alta).ClickAsync(new MouseEventArgs());
        cut.Find("[role=dialog]").TextContent.Should().Contain(alta);
        return cut;
    }

    [Theory]
    [InlineData("", "Trabajadores")]
    [InlineData("?pestana=Solicitudes", "Solicitudes")]
    public async Task Cambiar_el_Id_con_un_dialogo_de_Actividades_abre_la_pestaña_del_nuevo_contrato(string consulta, string esperada)
    {
        var otro = Guid.NewGuid();
        var mediador = Preparar(Contrato() with { Actividades = [] }, Contrato(id: otro));
        var cut = await AbrirDialogoDeActividadesAsync();

        await cut.InvokeAsync(() => Services.GetRequiredService<NavigationManager>().NavigateTo($"/inbound/contratos/{otro}{consulta}"));
        cut.Render(p => p.Add(c => c.Id, otro));

        Cargada(cut).Find("[role=tab][aria-selected=true]").TextContent.Should().Contain(esperada);
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Select(q => q.Id).Should().Equal(ContratoId, otro);
    }

    [Fact]
    public async Task Cambiar_la_direccion_del_mismo_contrato_conserva_el_dialogo_y_su_seleccion_sin_saltar_al_cerrar()
    {
        var mediador = Preparar(Contrato() with { Actividades = [] });
        var cut = await AbrirDialogoDeActividadesAsync();
        var actividad = cut.Find("[role=dialog] option:not([value=''])").GetAttribute("value")!;
        await cut.Find("[role=dialog] select").ChangeAsync(new ChangeEventArgs { Value = actividad });

        await cut.InvokeAsync(() => Services.GetRequiredService<NavigationManager>().NavigateTo($"/inbound/contratos/{ContratoId}?pestana=Solicitudes"));

        cut.Instance.Pestana.Should().Be("Solicitudes");
        cut.Find("[role=tab][aria-selected=true]").TextContent.Should().Contain("Actividades");
        cut.Find("[role=dialog]").TextContent.Should().Contain("Añadir Actividad");
        cut.FindComponent<CampoSelect>().Instance.Valor.Should().Be(actividad);
        await cut.FindAll(".modal-pie button").Single(b => b.TextContent.Trim() == "Descartar cambios").ClickAsync(new MouseEventArgs());
        await cut.FindComponent<ConfirmarDescartarCambios>().Find(".boton-destructivo").ClickAsync(new MouseEventArgs());
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        cut.Find("[role=tab][aria-selected=true]").TextContent.Should().Contain("Actividades");
        mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Should().ContainSingle();
    }

    [Fact]
    public async Task Cambiar_la_direccion_del_mismo_contrato_conserva_la_pestaña_y_el_motivo_de_No_aplica()
    {
        const string motivo = "La póliza del grupo cubre este Centro";
        var mediador = Preparar(Contrato());
        var navegacion = Services.GetRequiredService<NavigationManager>();
        navegacion.NavigateTo($"/inbound/contratos/{ContratoId}?pestana=Requerimientos");
        var cut = Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));
        await cut.Find("[data-accion=marcar]").ClickAsync(new MouseEventArgs());
        await cut.Find("[data-pieza=fila-no-aplica] textarea").InputAsync(new ChangeEventArgs { Value = motivo });

        await cut.InvokeAsync(() => navegacion.NavigateTo($"/inbound/contratos/{ContratoId}?pestana=Solicitudes"));

        cut.Instance.Pestana.Should().Be("Solicitudes");
        cut.Find("[role=tab][aria-selected=true]").TextContent.Should().Contain("Requerimientos");
        cut.FindComponent<CampoTextarea>().Instance.Valor.Should().Be(motivo);
        mediador.Enviadas.OfType<ObtenerRequisitosNoAplicaContratoQuery>().Should().ContainSingle();
    }

    [Fact]
    public async Task Cambiar_la_direccion_del_mismo_contrato_no_relee_la_ficha_ni_sustituye_la_eleccion_manual()
    {
        var mediador = Preparar(Contrato());
        var cut = DetalleEnSolicitudes();
        var navegacion = Services.GetRequiredService<NavigationManager>();
        await cut.FindAll("[role=tab]").Single(t => t.TextContent.Contains("Trabajadores")).ClickAsync(new MouseEventArgs());

        await cut.InvokeAsync(() => navegacion.NavigateTo($"/inbound/contratos/{ContratoId}?pestana=Empresas"));

        cut.Instance.Pestana.Should().Be("Empresas");
        cut.Find("[role=tab][aria-selected=true]").TextContent.Should().Contain("Trabajadores");
        mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Should().ContainSingle();
    }

    [Fact]
    public void Un_contrato_que_no_existe_o_no_se_ve_enseña_la_ficha_no_encontrada()
    {
        Preparar();

        var cut = Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, Guid.NewGuid())));

        cut.Markup.Should().NotContain("Montajes Moncayo S.L.");
        cut.Markup.Should().Contain("ficha-no-encontrada");
    }

    [Fact]
    public async Task Finalizar_pide_confirmacion_y_envia_el_cierre_con_la_version_leida()
    {
        var mediador = Preparar(Contrato(fin: new DateOnly(2099, 12, 31)));
        var cut = Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));

        await cut.FindAll("button").First(b => b.TextContent.Trim() == "Finalizar").ClickAsync(new MouseEventArgs());
        cut.Markup.Should().Contain("Finalizar contrato").And.Contain("dejará de dar acceso al Centro")
            .And.NotContain("está suspendido", "el mensaje del Suspendido no vale para un Activo");
        await cut.FindAll("button").Last(b => b.TextContent.Trim() == "Finalizar").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => mediador.Enviadas.OfType<CerrarContratoAccesoCommand>().Should().ContainSingle());
        var cierre = mediador.Enviadas.OfType<CerrarContratoAccesoCommand>().Single();
        cierre.Id.Should().Be(ContratoId);
        cierre.Version.Should().Be(VersionContrato);
    }

    [Fact]
    public void Consulta_no_ve_las_acciones_del_detalle()
    {
        this.ConRolDeEscritura(Roles.Consulta);
        Preparar(Contrato(fin: new DateOnly(2099, 12, 31)));

        var cut = Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));

        cut.Find("h1").TextContent.Should().Contain("Montajes Moncayo S.L.");
        cut.FindAll("button").Select(b => b.TextContent.Trim()).Should().NotContain("Renovar").And.NotContain("Finalizar");
    }

    // DECISION_LOG 2026-12-06: un Suspendido ya empezado se finaliza como un Activo (un vínculo equivocado tiene salida).
    [Fact]
    public async Task Un_contrato_Suspendido_ya_empezado_se_renueva_y_se_finaliza_sin_prometer_que_deja_de_dar_acceso()
    {
        var mediador = Preparar(Contrato(EstadoContratoAcceso.Suspendido, fin: new DateOnly(2099, 12, 31)));
        var cut = Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));

        var botones = cut.FindAll("button").Select(b => b.TextContent.Trim()).ToList();
        botones.Should().Contain("Renovar").And.Contain("Finalizar");
        cut.Markup.Should().NotContain("Más acciones del contrato", "sin Cancelar ni Eliminar posibles no hay menú vacío");

        await cut.FindAll("button").First(b => b.TextContent.Trim() == "Finalizar").ClickAsync(new MouseEventArgs());
        cut.Markup.Should().Contain("Finalizar contrato").And.Contain("está suspendido").And.Contain("no volverá a dar acceso al Centro")
            .And.NotContain("dejará de dar acceso", "un Suspendido ya no da acceso");
        await cut.FindAll("button").Last(b => b.TextContent.Trim() == "Finalizar").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => mediador.Enviadas.OfType<CerrarContratoAccesoCommand>().Should().ContainSingle()
            .Which.Should().Match<CerrarContratoAccesoCommand>(c => c.Id == ContratoId && c.Version == VersionContrato));
    }

    [Fact]
    public void Un_contrato_Suspendido_que_aun_no_ha_empezado_no_se_finaliza()
    {
        Preparar(Contrato(EstadoContratoAcceso.Suspendido, fin: new DateOnly(2099, 12, 31), inicio: new DateOnly(2098, 1, 1)));

        var cut = Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));

        cut.FindAll("button").Select(b => b.TextContent.Trim()).Should().Contain("Renovar")
            .And.NotContain("Finalizar", "antes del inicio un Suspendido no se finaliza: se elimina");
    }

    // Toda esta clase pulsa con ClickAsync y cambia con ChangeAsync, nunca con Click() ni Change(): los síncronos de
    // bUnit son fire-and-forget (ver TiposDocumentoVacioPorFiltroTests). MediadorDePrueba.Send hace Task.Yield, así
    // que las continuaciones de la carga vuelven al Dispatcher por el pool de hilos; si alguna sigue en cola cuando el
    // test pulsa, Click() devuelve el control antes de que el manejador corra y la aserción siguiente mira el DOM de
    // antes. Pasó en el menú «Más acciones» (run 46489205667 de main: FindAll("[role=menuitem]") llegó vacío, 1 fallo
    // de 15.381 tests). ClickAsync y ChangeAsync esperan al manejador y al repintado.
    [Fact]
    public async Task Un_contrato_Pendiente_que_aun_no_ha_empezado_se_elimina_y_ya_no_se_cancela_desde_el_menu()
    {
        var mediador = Preparar(Contrato(EstadoContratoAcceso.PendienteDeConfirmar, fin: new DateOnly(2099, 12, 31), inicio: new DateOnly(2098, 1, 1)));
        var cut = Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));

        cut.FindAll("button").Select(b => b.TextContent.Trim()).Should().NotContain("Finalizar");
        cut.Markup.Should().Contain("Más acciones del contrato");
        await cut.Find("button[aria-haspopup=menu]").ClickAsync(new MouseEventArgs());

        cut.FindAll("[role=menuitem]").Select(i => i.TextContent.Trim()).Should().Equal("Eliminar");
    }

    [Fact]
    public async Task Eliminar_pide_confirmacion_y_envia_la_baja_con_la_version_leida()
    {
        var mediador = Preparar(Contrato(EstadoContratoAcceso.PendienteDeConfirmar, fin: new DateOnly(2099, 12, 31), inicio: new DateOnly(2098, 1, 1)));
        var cut = Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));

        await cut.Find("button[aria-haspopup=menu]").ClickAsync(new MouseEventArgs());
        await cut.FindAll("[role=menuitem]").First(i => i.TextContent.Trim() == "Eliminar").ClickAsync(new MouseEventArgs());
        await cut.FindAll("button").Last(b => b.TextContent.Trim() == "Eliminar").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => mediador.Enviadas.OfType<EliminarContratoAccesoCommand>().Should().ContainSingle());
        var baja = mediador.Enviadas.OfType<EliminarContratoAccesoCommand>().Single();
        baja.Id.Should().Be(ContratoId);
        baja.Version.Should().Be(VersionContrato);
    }

    [Fact]
    public async Task Si_la_relectura_tras_un_fallo_ya_no_encuentra_el_contrato_la_ficha_no_conserva_sus_acciones()
    {
        var mediador = Preparar(Contrato(EstadoContratoAcceso.PendienteDeConfirmar, fin: new DateOnly(2099, 12, 31), inicio: new DateOnly(2098, 1, 1)));
        var cut = Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));
        await cut.Find("button[aria-haspopup=menu]").ClickAsync(new MouseEventArgs());
        await cut.FindAll("[role=menuitem]").First(i => i.TextContent.Trim() == "Eliminar").ClickAsync(new MouseEventArgs());
        // Otra sesión lo ha eliminado: la baja falla y la relectura ya no lo devuelve.
        mediador.RespuestaEliminar = () => Result.Fallo(Error.Crear("ContratoAcceso.NoEncontrado", "Ese contrato ya no está."));
        mediador.Contratos = [];

        await cut.FindAll("button").Last(b => b.TextContent.Trim() == "Eliminar").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.FindComponents<FichaNoEncontrada>().Should().ContainSingle());
        cut.FindAll("button[aria-haspopup=menu]").Should().BeEmpty();
        cut.FindAll("button").Select(b => b.TextContent.Trim()).Should().NotContain("Eliminar");
    }

    [Fact]
    public void Con_el_inicio_ya_pasado_un_contrato_Activo_no_se_cancela_ni_se_elimina()
    {
        Preparar(Contrato(fin: new DateOnly(2099, 12, 31)));

        var cut = Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));

        cut.Markup.Should().NotContain("Más acciones del contrato");
    }

    [Fact]
    public void Consulta_no_abre_el_drawer_de_condiciones_con_editar_en_la_URL()
    {
        this.ConRolDeEscritura(Roles.Consulta);
        Preparar(Contrato(fin: new DateOnly(2099, 12, 31)));
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/inbound/contratos/{ContratoId}?editar=true");

        var cut = Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));

        cut.Markup.Should().NotContain("Editar contrato de acceso");
    }

    // ------------------------------------------------------------ Vincular (maqueta del 2026-12-05, tableros 1 a 6)

    private static readonly DateOnly FinFuturo = new(2099, 12, 31);

    private static ContratoAccesoDto SinVincular(EstadoContratoAcceso estado = EstadoContratoAcceso.PendienteDeConfirmar) =>
        Contrato(estado, fin: FinFuturo, inicio: new DateOnly(2098, 1, 1), vinculado: false);

    private IRenderedComponent<ContratoAccesoDetalle> DetalleSinVincular(MediadorDePrueba? mediador = null)
    {
        Preparar(mediador ?? new MediadorDePrueba { Contratos = [SinVincular()] });
        return Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));
    }

    private static async Task AbrirVincularAsync(IRenderedComponent<ContratoAccesoDetalle> cut)
    {
        await cut.FindAll("button").First(b => b.TextContent.Trim() == "Vincular contrato").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => cut.Find("[data-pieza=dialogo-vincular]"));
    }

    private static AngleSharp.Dom.IElement PrincipalDelDialogo(IRenderedComponent<ContratoAccesoDetalle> cut) =>
        cut.FindAll(".modal-pie button.boton-primario").Single();

    private static IReadOnlyList<string> BotonesDelPie(IRenderedComponent<ContratoAccesoDetalle> cut) =>
        cut.FindAll(".modal-pie button").Select(b => b.TextContent.Trim()).ToList();

    [Fact]
    public void Sin_vincular_enseña_el_indicador_aparte_la_tarjeta_y_Vincular_contrato_como_unico_primario()
    {
        var cut = DetalleSinVincular();

        var datos = cut.Find("[data-pieza=datos-contrato]").TextContent;
        datos.Should().Contain("Sin vincular").And.Contain("Pendiente de confirmar", "el indicador va aparte del estado, no lo sustituye");
        cut.Find("[data-pieza=vinculo-contrato]").TextContent.Should().Contain("Vínculo con la Empresa contratista")
            .And.Contain("Sin vincular").And.Contain("Montajes Moncayo S.L.").And.Contain("B12345674")
            .And.Contain("Hasta que lo vincules, la Empresa contratista no puede aceptarlo");
        var botones = cut.FindAll("button").Select(b => b.TextContent.Trim()).ToList();
        botones.Should().Contain("Vincular contrato").And.Contain("Editar").And.NotContain("Renovar").And.NotContain("Finalizar");
        cut.FindAll(".boton-primario").Should().ContainSingle("un solo primario por cabecera");
        cut.Find("button.boton-primario").TextContent.Trim().Should().Be("Vincular contrato");
    }

    [Fact]
    public void Un_contrato_cerrado_sin_vincular_no_ofrece_Vincular_contrato()
    {
        var cut = DetalleSinVincular(new MediadorDePrueba { Contratos = [Contrato(EstadoContratoAcceso.Cancelado, fin: FinFuturo, vinculado: false)] });

        cut.FindAll("button").Select(b => b.TextContent.Trim()).Should().NotContain("Vincular contrato");
        cut.Find("[data-pieza=datos-contrato]").TextContent.Should().Contain("Cancelado").And.NotContain("Sin vincular");
    }

    [Fact]
    public void Quien_solo_consulta_no_ve_Vincular_contrato_y_la_tarjeta_dice_quien_lo_vincula()
    {
        this.ConRolDeEscritura(Roles.Consulta);

        var cut = DetalleSinVincular();

        cut.FindAll("button").Select(b => b.TextContent.Trim()).Should().NotContain("Vincular contrato");
        cut.Find("[data-pieza=vinculo-contrato]").TextContent.Should().Contain("Lo vincula un Gestor CAE con permiso de gestión");
    }

    [Fact]
    public async Task El_dialogo_enseña_razon_social_y_CIF_como_datos_y_vincula_con_la_version_leida()
    {
        var mediador = new MediadorDePrueba { Contratos = [SinVincular()] };
        var cut = DetalleSinVincular(mediador);

        await AbrirVincularAsync(cut);

        var dialogo = cut.Find("[data-pieza=dialogo-vincular]");
        dialogo.TextContent.Should().Contain("Montajes Moncayo S.L.").And.Contain("B12345674").And.Contain("Solo se vincula una vez");
        cut.Find(".modal-contenido h2").TextContent.Should().Be("¿Vincular este contrato?");
        dialogo.QuerySelector("[data-pieza=confirma-cuenta]")!.TextContent.Trim().Should().Be(
            "TALVEG buscará la cuenta de Montajes Moncayo S.L. por su CIF, B12345674, y vinculará el contrato si la encuentra.");
        dialogo.QuerySelectorAll("[data-pieza=confirma-cuenta] strong").Select(d => d.TextContent).Should().Equal("Montajes Moncayo S.L.", "B12345674");
        dialogo.QuerySelectorAll("input, textarea, select").Should().BeEmpty("nadie teclea un identificador");
        BotonesDelPie(cut).Should().Equal("Cancelar", "Vincular contrato");

        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => mediador.Enviadas.OfType<VincularTenantContratistaCommand>().Should().ContainSingle());
        var orden = mediador.Enviadas.OfType<VincularTenantContratistaCommand>().Single();
        orden.ContratoAccesoId.Should().Be(ContratoId);
        orden.Version.Should().Be(VersionContrato);
        orden.CifConfirmado.Should().Be("B12345674");
        mediador.Enviadas.OfType<VincularComoEnContratoCommand>().Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_cambio_de_CIF_exige_otra_pulsacion_con_el_nuevo_CIF_a_la_vista(bool fichaActualizada)
    {
        const string visto = " b12345674 ";
        var mediador = new MediadorDePrueba
        {
            Contratos = [SinVincular()],
            CifEmpresaContratista = visto,
            RespuestaVinculo = Result.Fallo(VinculoTenantContratistaErrores.CifModificado)
        };
        var cut = DetalleSinVincular(mediador);
        await AbrirVincularAsync(cut);
        cut.Find("[data-pieza=dialogo-vincular]").TextContent.Should().Contain(visto);
        if (fichaActualizada)
            mediador.CifEmpresaContratista = "B12345674";

        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Find("[data-pieza=dialogo-vincular] [role=alert]").TextContent.Should().Contain("ha cambiado"));
        mediador.Enviadas.OfType<VincularTenantContratistaCommand>().Should().ContainSingle().Which.CifConfirmado.Should().Be(visto);
        PrincipalDelDialogo(cut).HasAttribute("disabled").Should().Be(!fichaActualizada);
        if (!fichaActualizada)
            return;

        cut.Find("[data-pieza=dialogo-vincular]").TextContent.Should().Contain("B12345674").And.NotContain(visto);
        mediador.RespuestaVinculo = Result.Exito();
        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());
        mediador.Enviadas.OfType<VincularTenantContratistaCommand>().Select(c => c.CifConfirmado).Should().Equal(visto, "B12345674");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Sin_ficha_o_sin_CIF_se_explica_por_que_no_se_puede_confirmar(bool conAtajo, bool conFicha)
    {
        Preparar(new MediadorDePrueba
        {
            Referencia = conAtajo ? new ContratoReferenciaVinculoDto(Guid.NewGuid(), CentroId, new DateOnly(2026, 1, 1), null) : null,
        });
        var fila = conFicha ? new ContratoAccesoFila(SinVincular(), "Montajes Moncayo S.L.", null, null, null) : null;
        var cut = Render<DialogoVincularContrato>(p => p.Add(c => c.Visible, true).Add(c => c.ContratoId, ContratoId).Add(c => c.Fila, fila));

        cut.WaitForAssertion(() => cut.FindAll(".modal-pie button").First(b => b.TextContent.Trim() == "Cancelar").HasAttribute("disabled").Should().BeFalse());
        cut.Find("[data-pieza=dialogo-vincular]").GetAttribute("data-fase").Should().Be(conAtajo ? "Atajo" : "Confirmar");
        cut.Find("[data-pieza=dialogo-vincular] [role=alert]").TextContent.Should().Contain(conFicha
            ? "completar el CIF en la ficha de la Empresa contratista" : "La ficha del contrato no está disponible");
        cut.Find(".modal-pie button.boton-primario").HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public async Task Si_cambia_el_CIF_en_el_atajo_se_anuncia_la_busqueda_por_CIF_antes_de_la_segunda_pulsacion()
    {
        var mediador = new MediadorDePrueba
        {
            Contratos = [SinVincular()],
            Referencia = new ContratoReferenciaVinculoDto(Guid.NewGuid(), CentroId, new DateOnly(2026, 1, 1), null),
            CifEmpresaContratista = "b12345674",
            RespuestaVinculo = Result.Fallo(VinculoTenantContratistaErrores.CifModificado),
        };
        var cut = DetalleSinVincular(mediador);
        await AbrirVincularAsync(cut);
        cut.WaitForAssertion(() => cut.Find("[data-pieza=dialogo-vincular]").GetAttribute("data-fase").Should().Be("Atajo"));
        mediador.CifEmpresaContratista = "B10380194";

        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Find("[data-pieza=dialogo-vincular] [role=alert]").TextContent.Should().Contain("buscará la cuenta por el nuevo CIF"));
        cut.Find("[data-pieza=dialogo-vincular]").TextContent.Should().Contain("B10380194");
        PrincipalDelDialogo(cut).TextContent.Trim().Should().Be("Buscar por el CIF y vincular");
        mediador.Enviadas.OfType<VincularComoEnContratoCommand>().Should().ContainSingle().Which.CifConfirmado.Should().Be("b12345674");
        mediador.Enviadas.OfType<VincularTenantContratistaCommand>().Should().BeEmpty();

        mediador.RespuestaVinculo = Result.Exito();
        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());
        mediador.Enviadas.OfType<VincularTenantContratistaCommand>().Should().ContainSingle().Which.CifConfirmado.Should().Be("B10380194");
    }

    [Fact]
    public async Task Mientras_busca_la_cuenta_el_dialogo_no_se_puede_cerrar_ni_repetir()
    {
        var espera = new TaskCompletionSource();
        var mediador = new MediadorDePrueba { Contratos = [SinVincular()], EsperaVinculo = espera };
        var cut = DetalleSinVincular(mediador);
        await AbrirVincularAsync(cut);

        _ = PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Find("[data-pieza=dialogo-vincular]").TextContent.Should().Contain("Buscando la cuenta con ese CIF…"));
        cut.FindAll(".modal-pie button").Should().OnlyContain(b => b.HasAttribute("disabled"));
        espera.SetResult();
        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=dialogo-vincular]").Should().BeEmpty());
        mediador.Enviadas.OfType<VincularTenantContratistaCommand>().Should().ContainSingle();
    }

    [Fact]
    public async Task Tras_vincular_el_contrato_queda_Pendiente_de_confirmar_sin_boton_principal()
    {
        var mediador = new MediadorDePrueba { Contratos = [SinVincular()] };
        mediador.AlVincular = () => mediador.Contratos = [Contrato(EstadoContratoAcceso.PendienteDeConfirmar, fin: FinFuturo, inicio: new DateOnly(2098, 1, 1), vinculado: true)];
        var cut = DetalleSinVincular(mediador);
        await AbrirVincularAsync(cut);

        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Find("[data-pieza=datos-contrato]").TextContent.Should().Contain("Pendiente de confirmar"));
        cut.FindAll("[data-pieza=dialogo-vincular]").Should().BeEmpty();
        cut.Find("[data-pieza=vinculo-contrato]").TextContent.Should().Contain("Pendiente de aceptación por la Empresa contratista")
            .And.Contain("Solo se vincula una vez");
        cut.FindAll("button").Select(b => b.TextContent.Trim()).Should().NotContain("Vincular contrato");
        cut.FindAll("button.boton-primario").Should().BeEmpty("vinculado y sin renovar, la cabecera se queda sin primario");
        cut.Markup.Should().NotContain("Sin vincular");
        Services.GetRequiredService<ToastService>().Mensajes.Select(m => m.Mensaje).Should().ContainSingle()
            .Which.Should().Be("Has vinculado el contrato de Planta Zaragoza Norte con Montajes Moncayo S.L. Ahora lo tiene que aceptar la Empresa contratista.");
    }

    [Fact]
    public async Task Ya_vinculado_es_un_resultado_propio_y_Actualizar_la_ficha_vuelve_a_leer_el_contrato()
    {
        var mediador = new MediadorDePrueba { Contratos = [SinVincular()], RespuestaVinculo = Result.Fallo(VinculoTenantContratistaErrores.YaVinculado) };
        var cut = DetalleSinVincular(mediador);
        await AbrirVincularAsync(cut);

        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Find("[data-pieza=dialogo-vincular]").TextContent.Should().Contain("Solo se vincula una vez. Si hay que corregirlo, elimina este contrato y da de alta otro"));
        cut.Find(".modal-contenido h2").TextContent.Should().Be("Este contrato ya está vinculado");
        BotonesDelPie(cut).Should().Equal("Cerrar", "Actualizar la ficha");
        var lecturas = mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Count();

        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Count().Should().BeGreaterThan(lecturas));
        cut.FindAll("[data-pieza=dialogo-vincular]").Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_coincidencia_no_cambia_el_contrato_y_ofrece_solo_copiar_el_CIF()
    {
        var mediador = new MediadorDePrueba { Contratos = [SinVincular()], RespuestaVinculo = Result.Fallo(VinculoTenantContratistaErrores.SinCoincidencia) };
        var cut = DetalleSinVincular(mediador);
        await AbrirVincularAsync(cut);

        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Find(".modal-contenido h2").TextContent.Should().Be("No se ha podido vincular con el CIF B12345674"));
        var dialogo = cut.Find("[data-pieza=dialogo-vincular]").TextContent;
        dialogo.Should().Contain("No se ha completado el vínculo con el CIF B12345674").And.NotContain("sigue dado de alta");
        dialogo.Should().NotContainAny("Invita", "Enviar", "aviso desde TALVEG", "todavía no tiene cuenta");
        BotonesDelPie(cut).Should().Equal("Copiar el CIF", "Cerrar");
        cut.FindAll(".modal-pie button.boton-primario").Should().BeEmpty();
        cut.Find("[data-pieza=datos-contrato]").TextContent.Should().Contain("Sin vincular");
    }

    [Fact]
    public async Task Al_llegar_al_limite_dice_que_pruebe_mas_tarde_sin_cifras_ni_hora()
    {
        var mediador = new MediadorDePrueba { Contratos = [SinVincular()], RespuestaVinculo = Result.Fallo(CotejoCifErrores.LimiteSuperado) };
        var cut = DetalleSinVincular(mediador);
        await AbrirVincularAsync(cut);

        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Find(".modal-contenido h2").TextContent.Should().Be("Has alcanzado el límite de consultas"));
        var dialogo = cut.Find("[data-pieza=dialogo-vincular]").TextContent;
        dialogo.Should().Contain("Prueba de nuevo más tarde.").And.NotContain("sigue sin vincular");
        dialogo.Should().NotMatchRegex(@"\d", "sin cifras ni hora de desbloqueo");
        BotonesDelPie(cut).Should().Equal("Cerrar");
    }

    [Fact]
    public async Task Un_error_inesperado_del_vinculo_sale_como_aviso_generico_y_deja_reintentar()
    {
        var mediador = new MediadorDePrueba { Contratos = [SinVincular()], RespuestaVinculo = Result.Fallo(Error.Crear("X.Interno", "detalle tecnico interno")) };
        var cut = DetalleSinVincular(mediador);
        await AbrirVincularAsync(cut);

        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Find("[data-pieza=dialogo-vincular] [role=alert]").TextContent.Should().Contain("No se ha podido vincular el contrato").And.Contain("Comprueba el contrato antes de volver a intentarlo").And.NotContain("No se ha cambiado nada"));
        cut.Markup.Should().NotContain("detalle tecnico interno");
        PrincipalDelDialogo(cut).HasAttribute("disabled").Should().BeFalse("el botón principal vuelve a estar activo");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_otro_contrato_vinculado_el_atajo_vincula_sin_buscar_por_CIF(bool papelInbound)
    {
        var referencia = new ContratoReferenciaVinculoDto(Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31));
        var mediador = new MediadorDePrueba
        {
            Contratos = [SinVincular()],
            Referencia = referencia,
            NucleoSinAmbitoInbound = papelInbound
        };
        var cut = DetalleSinVincular(mediador);

        await AbrirVincularAsync(cut);

        cut.WaitForAssertion(() => cut.Find(".modal-contenido h2").TextContent.Should().Be("Montajes Moncayo S.L. ya está vinculada en otro contrato"));
        var dialogo = cut.Find("[data-pieza=dialogo-vincular]").TextContent;
        dialogo.Should().Contain("sin volver a buscarla por el CIF").And.Contain("Como en").And.Contain("Nave de referencia").And.Contain("Solo se vincula una vez");
        mediador.Enviadas.OfType<ObtenerDatosDeFilasContratoAccesoQuery>().Should()
            .ContainSingle(q => q.ContratoIds.Count == 1 && q.ContratoIds[0] == referencia.Id);
        BotonesDelPie(cut).Should().Equal("Cancelar", "Vincular contrato");
        cut.Find("[data-pieza=dialogo-vincular]").QuerySelectorAll("button").Select(b => b.TextContent.Trim()).Should().Contain("Buscar por el CIF");

        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => mediador.Enviadas.OfType<VincularComoEnContratoCommand>().Should().ContainSingle());
        mediador.Enviadas.OfType<VincularComoEnContratoCommand>().Single().Version.Should().Be(VersionContrato);
        mediador.Enviadas.OfType<VincularComoEnContratoCommand>().Single().CifConfirmado.Should().Be("B12345674");
        mediador.Enviadas.OfType<VincularTenantContratistaCommand>().Should().BeEmpty("el atajo no busca por CIF ni gasta límite");
    }

    [Fact]
    public async Task Buscar_por_el_CIF_desde_el_atajo_lleva_al_dialogo_normal_y_vincula_por_CIF()
    {
        var referencia = new ContratoReferenciaVinculoDto(Guid.NewGuid(), CentroId, new DateOnly(2026, 1, 1), null);
        var mediador = new MediadorDePrueba { Contratos = [SinVincular()], Referencia = referencia };
        var cut = DetalleSinVincular(mediador);
        await AbrirVincularAsync(cut);
        cut.WaitForAssertion(() => cut.Find("[data-pieza=dialogo-vincular]").GetAttribute("data-fase").Should().Be("Atajo"));

        await cut.Find("[data-pieza=dialogo-vincular]").QuerySelectorAll("button").First(b => b.TextContent.Trim() == "Buscar por el CIF").ClickAsync(new MouseEventArgs());

        cut.Find("[data-pieza=dialogo-vincular]").GetAttribute("data-fase").Should().Be("Confirmar");
        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => mediador.Enviadas.OfType<VincularTenantContratistaCommand>().Should().ContainSingle());
        mediador.Enviadas.OfType<VincularComoEnContratoCommand>().Should().BeEmpty();
    }

    // El alta crea el contrato Activo y sin vincular: vincular no puede quitar Renovar ni Finalizar, o un contrato ya empezado se queda sin salida.
    [Fact]
    public async Task Un_contrato_Activo_sin_vincular_ofrece_Vincular_como_primario_y_conserva_Renovar_y_Finalizar()
    {
        var mediador = new MediadorDePrueba { Contratos = [Contrato(fin: FinFuturo, vinculado: false)] };
        mediador.AlVincular = () => mediador.Contratos = [Contrato(fin: FinFuturo, vinculado: true)];
        var cut = DetalleSinVincular(mediador);

        cut.FindAll("button.boton-primario").Should().ContainSingle().Which.TextContent.Trim().Should().Be("Vincular contrato");
        cut.FindAll("button").Select(b => b.TextContent.Trim()).Should().Contain("Renovar").And.Contain("Finalizar").And.Contain("Editar");
        cut.Find("[data-pieza=datos-contrato]").TextContent.Should().Contain("Activo").And.Contain("Sin vincular");
        var tarjeta = cut.Find("[data-pieza=vinculo-contrato]").TextContent;
        tarjeta.Should().Contain("todavía no está unido").And.NotContain("no puede aceptarlo", "un contrato Activo no tiene nada que confirmar");

        await AbrirVincularAsync(cut);
        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=dialogo-vincular]").Should().BeEmpty());
        Services.GetRequiredService<ToastService>().Mensajes.Select(m => m.Mensaje).Should().ContainSingle()
            .Which.Should().Be("Has vinculado el contrato de Planta Zaragoza Norte con Montajes Moncayo S.L.");
        cut.WaitForAssertion(() => cut.FindAll("button.boton-primario").Should().ContainSingle().Which.TextContent.Trim().Should().Be("Renovar"));
    }

    [Fact]
    public async Task Si_el_atajo_ya_no_vale_el_dialogo_lo_dice_y_vuelve_a_la_busqueda_por_CIF()
    {
        var referencia = new ContratoReferenciaVinculoDto(Guid.NewGuid(), CentroId, new DateOnly(2026, 1, 1), null);
        var mediador = new MediadorDePrueba
        {
            Contratos = [SinVincular()],
            Referencia = referencia,
            RespuestaVinculo = Result.Fallo(VincularComoEnContratoCommandHandler.SinReferencia),
        };
        var cut = DetalleSinVincular(mediador);
        await AbrirVincularAsync(cut);
        cut.WaitForAssertion(() => cut.Find("[data-pieza=dialogo-vincular]").GetAttribute("data-fase").Should().Be("Atajo"));

        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Find("[data-pieza=dialogo-vincular]").GetAttribute("data-fase").Should().Be("Confirmar"));
        cut.Find("[data-pieza=dialogo-vincular]").TextContent.Should().Contain("El atajo ya no está disponible").And.Contain("buscará la cuenta por el CIF");
        mediador.Enviadas.OfType<VincularTenantContratistaCommand>().Should().BeEmpty("la búsqueda por CIF solo corre si la persona vuelve a pulsar");
    }

    [Fact]
    public void Un_contrato_cerrado_sin_vincular_no_dice_que_la_Empresa_contratista_lo_confirma()
    {
        var cut = DetalleSinVincular(new MediadorDePrueba { Contratos = [Contrato(EstadoContratoAcceso.Cancelado, fin: FinFuturo, vinculado: false)] });

        var tarjeta = cut.Find("[data-pieza=vinculo-contrato]").TextContent;
        tarjeta.Should().Contain("no está unido").And.NotContain("todavía").And.NotContain("no puede aceptarlo").And.NotContain("Gestor CAE con permiso");
    }

    [Fact]
    public async Task Renovar_como_secundario_de_un_contrato_Activo_sin_vincular_abre_la_renovacion_y_no_el_vinculo()
    {
        var cut = DetalleSinVincular(new MediadorDePrueba { Contratos = [Contrato(fin: FinFuturo, vinculado: false)] });

        await cut.FindAll("button.boton-secundario").First(b => b.TextContent.Trim() == "Renovar").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Renovar contrato"));
        cut.FindAll("[data-pieza=dialogo-vincular]").Should().BeEmpty();
    }
    [Fact]
    public async Task El_menu_de_un_contrato_sin_vincular_ya_no_ofrece_Cancelar_contrato()
    {
        var cut = DetalleSinVincular();

        await cut.Find("button[aria-haspopup=menu]").ClickAsync(new MouseEventArgs());

        cut.FindAll("[role=menuitem]").Select(i => i.TextContent.Trim()).Should().Equal("Eliminar");
        cut.Markup.Should().NotContain("Cancelar contrato");
    }

    [Fact]
    public void Un_contrato_vinculado_y_Activo_conserva_Renovar_como_primario_Finalizar_Editar_y_los_indicadores()
    {
        Preparar(Contrato(fin: FinFuturo, vinculado: true));

        var cut = DetalleEnSolicitudes();

        cut.FindAll("button.boton-primario").Should().ContainSingle().Which.TextContent.Trim().Should().Be("Renovar");
        cut.FindAll("button").Select(b => b.TextContent.Trim()).Should().Contain("Finalizar").And.Contain("Editar").And.NotContain("Vincular contrato");
        cut.Find("[data-pieza=datos-contrato]").TextContent.Should().Contain("Activo").And.NotContain("Sin vincular");
        cut.Find("[data-pieza=kpis-contrato]").TextContent.Should().Contain("10 por Empresa contratista");
        cut.Find("[data-pieza=vinculo-contrato]").TextContent.Should().Contain("El contrato está unido a la cuenta de Montajes Moncayo S.L.");
    }

    // ---- Salida para corregir un vínculo: el texto manda a lo que la pantalla ofrece de verdad en el estado del contrato (ronda 1, hallazgo 1)

    private static DateOnly InicioDelContrato(bool empezado) => empezado ? new DateOnly(2020, 1, 1) : new DateOnly(2098, 1, 1);

    private const string NingunaSalida = "finaliz|finalitz|elimin|rechaz|rebutj";

    private async Task AbrirDialogoDelContratoAsync(IRenderedComponent<ContratoAccesoDetalle> cut)
    {
        await cut.FindAll("button.boton-primario").First().ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => cut.Find("[data-pieza=dialogo-vincular]"));
    }

    [Theory]
    [InlineData("es-ES", EstadoContratoAcceso.Activo, true, "finaliza este contrato y da de alta otro", "elimin|rechaz")]
    [InlineData("es-ES", EstadoContratoAcceso.PendienteDeConfirmar, false, "elimina este contrato y da de alta otro", "finaliz|rechaz")]
    [InlineData("es-ES", EstadoContratoAcceso.PendienteDeConfirmar, true, "Si la empresa no es la correcta, escribe a Soporte TALVEG", "finaliz|elimin|rechaz")]
    [InlineData("es-ES", EstadoContratoAcceso.Suspendido, true, "finaliza este contrato y da de alta otro", "elimin|rechaz")]
    [InlineData("es-ES", EstadoContratoAcceso.Suspendido, false, "elimina este contrato y da de alta otro", "finaliz|rechaz")]
    [InlineData("ca-ES", EstadoContratoAcceso.Activo, true, "finalitza aquest contracte i dona'n d'alta un altre", "elimin|rebutj")]
    [InlineData("ca-ES", EstadoContratoAcceso.PendienteDeConfirmar, false, "elimina aquest contracte i dona'n d'alta un altre", "finalitz|rebutj")]
    [InlineData("ca-ES", EstadoContratoAcceso.PendienteDeConfirmar, true, "Si l'empresa no és la correcta, escriu a Suport TALVEG", "finalitz|elimin|rebutj")]
    [InlineData("ca-ES", EstadoContratoAcceso.Suspendido, true, "finalitza aquest contracte i dona'n d'alta un altre", "elimin|rebutj")]
    public void Un_contrato_vinculado_dice_como_corregirlo_con_la_salida_que_la_pantalla_ofrece(
        string cultura, EstadoContratoAcceso estado, bool empezado, string esperado, string prohibido)
    {
        using var _ = new CulturaTemporal(cultura);
        Preparar(Contrato(estado, fin: FinFuturo, inicio: InicioDelContrato(empezado), vinculado: true));

        var cut = Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));

        var aviso = cut.Find("[data-pieza=vinculo-contrato] .inbound-aviso").TextContent;
        aviso.Should().Contain(esperado).And.NotMatchRegex(prohibido);
    }

    [Theory]
    [InlineData("es-ES", EstadoContratoAcceso.Finalizado)]
    [InlineData("es-ES", EstadoContratoAcceso.Cancelado)]
    [InlineData("ca-ES", EstadoContratoAcceso.Finalizado)]
    [InlineData("ca-ES", EstadoContratoAcceso.Cancelado)]
    [InlineData("es-ES", EstadoContratoAcceso.Rechazado)]
    [InlineData("ca-ES", EstadoContratoAcceso.Rechazado)]
    public void Un_contrato_cerrado_y_vinculado_no_enseña_el_aviso_de_corregir_el_vinculo(string cultura, EstadoContratoAcceso estado)
    {
        using var _ = new CulturaTemporal(cultura);
        Preparar(Contrato(estado, fin: FinFuturo, vinculado: true));

        var cut = Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));

        cut.FindAll("[data-pieza=vinculo-contrato] .inbound-aviso").Should().BeEmpty();
        cut.Find("[data-pieza=vinculo-contrato]").TextContent.Should().NotContainAny("Solo se vincula una vez", "Només es vincula una vegada");
    }

    [Fact]
    public void Quien_solo_consulta_no_lee_una_salida_con_botones_que_no_ve_y_solo_se_le_dice_que_se_vincula_una_vez()
    {
        this.ConRolDeEscritura(Roles.Consulta);
        Preparar(Contrato(EstadoContratoAcceso.Activo, fin: FinFuturo, vinculado: true));

        var cut = Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));

        cut.FindAll("button").Select(b => b.TextContent.Trim()).Should().NotContain("Finalizar");
        cut.Find("[data-pieza=vinculo-contrato] .inbound-aviso").TextContent.Should().Contain("Solo se vincula una vez.").And.NotMatchRegex(NingunaSalida);
    }

    // El día de inicio es donde Finalizar (inicio <= hoy) y Eliminar (inicio > hoy) se separan: los límites se fijan con un «hoy» explícito.
    [Theory]
    [InlineData(EstadoContratoAcceso.Activo, 0, SalidaDeCorreccion.Finalizar)]
    [InlineData(EstadoContratoAcceso.Activo, 1, SalidaDeCorreccion.Eliminar)]
    [InlineData(EstadoContratoAcceso.Activo, -1, SalidaDeCorreccion.Finalizar)]
    [InlineData(EstadoContratoAcceso.PendienteDeConfirmar, 0, SalidaDeCorreccion.Soporte)]
    [InlineData(EstadoContratoAcceso.PendienteDeConfirmar, 1, SalidaDeCorreccion.Eliminar)]
    [InlineData(EstadoContratoAcceso.Suspendido, 0, SalidaDeCorreccion.Finalizar)]
    [InlineData(EstadoContratoAcceso.Suspendido, -1, SalidaDeCorreccion.Finalizar)]
    [InlineData(EstadoContratoAcceso.Suspendido, 1, SalidaDeCorreccion.Eliminar)]
    [InlineData(EstadoContratoAcceso.Finalizado, 1, SalidaDeCorreccion.Cerrado)]
    [InlineData(EstadoContratoAcceso.Cancelado, 0, SalidaDeCorreccion.Cerrado)]
    [InlineData(EstadoContratoAcceso.Rechazado, 1, SalidaDeCorreccion.Cerrado)]
    public void La_salida_para_corregir_un_vinculo_sigue_las_reglas_de_Finalizar_y_Eliminar_en_el_dia_de_inicio(
        EstadoContratoAcceso estado, int diasHastaElInicio, SalidaDeCorreccion esperada)
    {
        var hoy = new DateOnly(2026, 12, 6);

        ContratoAccesoUi.SalidaParaCorregir(estado, hoy.AddDays(diasHastaElInicio), hoy).Should().Be(esperada);
    }

    [Theory]
    [InlineData("es-ES", EstadoContratoAcceso.Activo, true, "Si te equivocas, tendrás que finalizar este contrato y dar de alta otro.")]
    [InlineData("es-ES", EstadoContratoAcceso.PendienteDeConfirmar, false, "Si te equivocas, tendrás que eliminar este contrato y dar de alta otro.")]
    [InlineData("es-ES", EstadoContratoAcceso.PendienteDeConfirmar, true, "Comprueba el CIF antes de vincular. Si te equivocas, escribe a Soporte TALVEG.")]
    [InlineData("es-ES", EstadoContratoAcceso.Suspendido, true, "Si te equivocas, tendrás que finalizar este contrato y dar de alta otro.")]
    [InlineData("ca-ES", EstadoContratoAcceso.Activo, true, "Si t'equivoques, hauràs de finalitzar aquest contracte i donar-ne d'alta un altre.")]
    [InlineData("ca-ES", EstadoContratoAcceso.PendienteDeConfirmar, false, "Si t'equivoques, hauràs d'eliminar aquest contracte i donar-ne d'alta un altre.")]
    [InlineData("ca-ES", EstadoContratoAcceso.PendienteDeConfirmar, true, "Comprova el CIF abans de vincular. Si t'equivoques, escriu a Suport TALVEG.")]
    [InlineData("ca-ES", EstadoContratoAcceso.Suspendido, true, "Si t'equivoques, hauràs de finalitzar aquest contracte i donar-ne d'alta un altre.")]
    public async Task El_dialogo_de_vincular_avisa_de_la_salida_que_hay_para_corregir_un_vinculo_equivocado(
        string cultura, EstadoContratoAcceso estado, bool empezado, string esperado)
    {
        using var _ = new CulturaTemporal(cultura);
        var cut = DetalleSinVincular(new MediadorDePrueba { Contratos = [Contrato(estado, fin: FinFuturo, inicio: InicioDelContrato(empezado), vinculado: false)] });

        await AbrirDialogoDelContratoAsync(cut);

        cut.FindAll("[data-pieza=dialogo-vincular] .inbound-aviso").Single().TextContent.Should().Contain(esperado);
    }

    [Theory]
    [InlineData("es-ES", EstadoContratoAcceso.Activo, true, "Si hay que corregirlo, finaliza este contrato y da de alta otro.")]
    [InlineData("es-ES", EstadoContratoAcceso.PendienteDeConfirmar, false, "Si hay que corregirlo, elimina este contrato y da de alta otro.")]
    [InlineData("es-ES", EstadoContratoAcceso.PendienteDeConfirmar, true, "Si la empresa no es la correcta, escribe a Soporte TALVEG.")]
    [InlineData("es-ES", EstadoContratoAcceso.Suspendido, true, "Si hay que corregirlo, finaliza este contrato y da de alta otro.")]
    [InlineData("ca-ES", EstadoContratoAcceso.Activo, true, "Si s'ha de corregir, finalitza aquest contracte i dona'n d'alta un altre.")]
    [InlineData("ca-ES", EstadoContratoAcceso.PendienteDeConfirmar, false, "Si s'ha de corregir, elimina aquest contracte i dona'n d'alta un altre.")]
    [InlineData("ca-ES", EstadoContratoAcceso.PendienteDeConfirmar, true, "Si l'empresa no és la correcta, escriu a Suport TALVEG.")]
    [InlineData("ca-ES", EstadoContratoAcceso.Suspendido, true, "Si s'ha de corregir, finalitza aquest contracte i dona'n d'alta un altre.")]
    public async Task El_resultado_ya_vinculado_manda_a_la_salida_que_la_pantalla_ofrece(
        string cultura, EstadoContratoAcceso estado, bool empezado, string esperado)
    {
        using var _ = new CulturaTemporal(cultura);
        var mediador = new MediadorDePrueba
        {
            Contratos = [Contrato(estado, fin: FinFuturo, inicio: InicioDelContrato(empezado), vinculado: false)],
            RespuestaVinculo = Result.Fallo(VinculoTenantContratistaErrores.YaVinculado),
        };
        var cut = DetalleSinVincular(mediador);
        await AbrirDialogoDelContratoAsync(cut);

        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Find("[data-pieza=dialogo-vincular]").GetAttribute("data-fase").Should().Be("YaVinculado"));
        cut.Find("[data-pieza=dialogo-vincular] p:not(.inbound-aviso)").TextContent.Should().Contain(esperado);
    }

    [Fact]
    public async Task Un_contrato_Suspendido_ya_empezado_sin_vincular_ofrece_Vincular_Renovar_y_Finalizar()
    {
        var mediador = new MediadorDePrueba { Contratos = [Contrato(EstadoContratoAcceso.Suspendido, fin: FinFuturo, vinculado: false)] };
        mediador.AlVincular = () => mediador.Contratos = [Contrato(EstadoContratoAcceso.Suspendido, fin: FinFuturo, vinculado: true)];
        var cut = DetalleSinVincular(mediador);

        cut.FindAll("button.boton-primario").Should().ContainSingle().Which.TextContent.Trim().Should().Be("Vincular contrato");
        var botones = cut.FindAll("button").Select(b => b.TextContent.Trim()).ToList();
        botones.Should().Contain("Renovar").And.Contain("Finalizar");
        cut.Find("[data-pieza=datos-contrato]").TextContent.Should().Contain("Suspendido").And.Contain("Sin vincular");
        cut.Find("[data-pieza=vinculo-contrato]").TextContent.Should().Contain("todavía no está unido").And.NotContain("no puede aceptarlo");

        await AbrirVincularAsync(cut);
        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=dialogo-vincular]").Should().BeEmpty());
        mediador.Enviadas.OfType<VincularTenantContratistaCommand>().Should().ContainSingle();
        cut.WaitForAssertion(() => Services.GetRequiredService<ToastService>().Mensajes.Select(m => m.Mensaje).Should().ContainSingle()
            .Which.Should().Be("Has vinculado el contrato de Planta Zaragoza Norte con Montajes Moncayo S.L.", "un Suspendido no espera confirmación"));
        cut.WaitForAssertion(() => cut.FindAll("button.boton-primario").Should().ContainSingle().Which.TextContent.Trim().Should().Be("Renovar"));
        cut.Find("[data-pieza=vinculo-contrato] .inbound-aviso").TextContent.Should().Contain("finaliza este contrato y da de alta otro");
    }

    [Theory]
    [InlineData("es-ES", "Has vinculado el contrato de Planta Zaragoza Norte con Montajes Moncayo S.L. Ahora lo tiene que aceptar la Empresa contratista.")]
    [InlineData("ca-ES", "Has vinculat el contracte de Planta Zaragoza Norte amb Montajes Moncayo S.L. Ara l'ha d'acceptar l'Empresa contractista.")]
    public async Task El_aviso_de_vinculado_sigue_el_texto_de_la_maqueta_en_es_y_en_ca(string cultura, string esperado)
    {
        using var _ = new CulturaTemporal(cultura);
        var mediador = new MediadorDePrueba { Contratos = [SinVincular()] };
        mediador.AlVincular = () => mediador.Contratos = [Contrato(EstadoContratoAcceso.PendienteDeConfirmar, fin: FinFuturo, inicio: new DateOnly(2098, 1, 1), vinculado: true)];
        var cut = DetalleSinVincular(mediador);
        await AbrirDialogoDelContratoAsync(cut);

        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => Services.GetRequiredService<ToastService>().Mensajes.Select(m => m.Mensaje).Should().ContainSingle().Which.Should().Be(esperado));
    }

    // ---- Dialogo: el atajo, el error genérico y la reapertura

    [Fact]
    public async Task Si_el_atajo_acaba_en_sin_coincidencia_no_dice_que_no_hay_cuenta_con_el_CIF_y_cae_a_la_busqueda_por_CIF()
    {
        var referencia = new ContratoReferenciaVinculoDto(Guid.NewGuid(), CentroId, new DateOnly(2026, 1, 1), null);
        var mediador = new MediadorDePrueba
        {
            Contratos = [SinVincular()],
            Referencia = referencia,
            RespuestaVinculo = Result.Fallo(VinculoTenantContratistaErrores.SinCoincidencia),
        };
        var cut = DetalleSinVincular(mediador);
        await AbrirVincularAsync(cut);
        cut.WaitForAssertion(() => cut.Find("[data-pieza=dialogo-vincular]").GetAttribute("data-fase").Should().Be("Atajo"));

        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Find("[data-pieza=dialogo-vincular]").GetAttribute("data-fase").Should().Be("Confirmar"));
        var dialogo = cut.Find("[data-pieza=dialogo-vincular]").TextContent;
        dialogo.Should().Contain("El atajo ya no está disponible").And.NotContain("no se puede vincular");
        cut.Find(".modal-contenido h2").TextContent.Should().Be("¿Vincular este contrato?");
        BotonesDelPie(cut).Should().Equal("Cancelar", "Vincular contrato");
        mediador.Enviadas.OfType<VincularTenantContratistaCommand>().Should().BeEmpty("la búsqueda por CIF solo corre si la persona vuelve a pulsar");
    }

    [Fact]
    public async Task Un_error_generico_del_vinculo_vuelve_a_leer_el_contrato_para_partir_de_la_version_vigente()
    {
        var mediador = new MediadorDePrueba { Contratos = [SinVincular()], RespuestaVinculo = Result.Fallo(Error.Crear("X.Interno", "detalle tecnico interno")) };
        var cut = DetalleSinVincular(mediador);
        await AbrirVincularAsync(cut);
        var lecturas = mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Count();

        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Find("[data-pieza=dialogo-vincular] [role=alert]"));
        cut.WaitForAssertion(() => mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Count().Should().BeGreaterThan(lecturas, "OnFallo vuelve a leer la ficha"));
    }

    [Theory]
    [InlineData("finalizado", false)]
    [InlineData("vinculado", false)]
    [InlineData("eliminado", false)]
    [InlineData("finalizado", true)]
    [InlineData("eliminado", true)]
    public async Task Si_la_relectura_dice_que_ya_no_admite_el_vinculo_el_dialogo_se_cierra_y_no_recomienda_invitar(string cambio, bool sinCoincidencia)
    {
        var mediador = ConInvitacion(new(null, null, false, true, Habilitada: true));
        mediador.RespuestaVinculo = Result.Fallo(sinCoincidencia ? VinculoTenantContratistaErrores.SinCoincidencia : Error.Crear("X.Conflicto", "otra version"));
        var cut = DetalleSinVincular(mediador);
        await AbrirVincularAsync(cut);
        mediador.Contratos = cambio switch
        {
            "finalizado" => [Contrato(EstadoContratoAcceso.Finalizado, fin: new DateOnly(2021, 1, 1), vinculado: false)],
            "vinculado" => [Contrato(EstadoContratoAcceso.Activo, fin: FinFuturo, vinculado: true)],
            _ => [],
        };

        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=dialogo-vincular]").Should().BeEmpty());
        cut.Markup.Should().NotContain("Enviar invitación al alta").And.NotContain("Invita a");
        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle()
            .Which.Mensaje.Should().Be("El contrato ha cambiado y ya no se puede vincular desde aquí.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_contrato_recibido_cierra_el_dialogo_aunque_falle_la_lectura_de_los_nombres(bool vinculado)
    {
        var mediador = new MediadorDePrueba { Contratos = [SinVincular()], RespuestaVinculo = Result.Fallo(Error.Crear("X.Conflicto", "otra version")) };
        var cut = DetalleSinVincular(mediador);
        await AbrirVincularAsync(cut);
        mediador.FallanLosNombres = true;
        mediador.Contratos = [vinculado
            ? Contrato(EstadoContratoAcceso.Activo, fin: FinFuturo, vinculado: true)
            : Contrato(EstadoContratoAcceso.Finalizado, fin: new DateOnly(2021, 1, 1), vinculado: false)];

        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=dialogo-vincular]").Should().BeEmpty());
        mediador.Enviadas.OfType<VincularTenantContratistaCommand>().Should().ContainSingle();
    }

    [Theory]
    [InlineData("B10380186", "Al confirmar, TALVEG buscará la cuenta por el nuevo CIF", false)]
    [InlineData(Dni, "Con un DNI o NIE, TALVEG no busca la cuenta.", true)]
    public async Task Si_el_CIF_cambia_tras_sin_coincidencia_vuelve_a_la_confirmacion_y_no_le_atribuye_el_resultado(
        string nuevo, string aviso, bool bloqueado)
    {
        var mediador = new MediadorDePrueba { Contratos = [SinVincular()], RespuestaVinculo = Result.Fallo(VinculoTenantContratistaErrores.SinCoincidencia) };
        var cut = DetalleSinVincular(mediador);
        await AbrirVincularAsync(cut);
        mediador.CifEmpresaContratista = nuevo;

        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Find("[data-pieza=dialogo-vincular] [role=alert]").TextContent.Should().Contain(aviso));
        cut.Find("[data-pieza=dialogo-vincular]").GetAttribute("data-fase").Should().Be("Confirmar");
        cut.Find(".modal-contenido h2").TextContent.Should().NotContain(nuevo);
        PrincipalDelDialogo(cut).HasAttribute("disabled").Should().Be(bloqueado);
    }

    [Fact]
    public async Task Con_el_resultado_a_la_vista_una_ficha_con_otro_CIF_no_cambia_el_que_se_cotejo()
    {
        var mediador = new MediadorDePrueba { Contratos = [SinVincular()], RespuestaVinculo = Result.Fallo(VinculoTenantContratistaErrores.SinCoincidencia) };
        var cut = DetalleSinVincular(mediador);
        await AbrirVincularAsync(cut);
        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());
        var dialogo = cut.FindComponent<DialogoVincularContrato>();
        cut.WaitForAssertion(() => dialogo.Find("[data-pieza=dialogo-vincular]").GetAttribute("data-fase").Should().Be("SinCoincidencia"));

        dialogo.Render(p => p.Add(c => c.Fila, dialogo.Instance.Fila! with { EmpresaCif = "B10380186" }));

        dialogo.Find(".modal-contenido h2").TextContent.Should().Be("No se ha podido vincular con el CIF B12345674");
        dialogo.Find("[data-pieza=dialogo-vincular]").TextContent.Should().Contain("CIF B12345674").And.NotContain("B10380186");
        dialogo.FindComponent<BotonCopiar>().Instance.Valor.Should().Be("B12345674");
    }

    [Fact]
    public async Task Sin_coincidencia_no_recomienda_invitar_si_no_se_puede_releer_la_invitacion()
    {
        var mediador = ConInvitacion(new(null, null, false, true, Habilitada: true));
        mediador.RespuestaVinculo = Result.Fallo(VinculoTenantContratistaErrores.SinCoincidencia);
        var cut = DetalleSinVincular(mediador);
        await AbrirVincularAsync(cut);
        mediador.LeerInvitacionAsync = _ => throw new InvalidOperationException("sin lectura");

        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Find("[data-pieza=dialogo-vincular]").GetAttribute("data-fase").Should().Be("SinCoincidencia"));
        cut.Find("[data-pieza=dialogo-vincular]").TextContent.Should().NotContain("Invita a");
        cut.Find("[data-pieza=vinculo-contrato]").TextContent.Should().Contain("No se ha podido consultar el estado de la invitación.");
    }

    [Fact]
    public async Task Al_reabrir_el_dialogo_tras_un_resultado_empieza_de_nuevo_en_la_fase_de_confirmar()
    {
        var mediador = new MediadorDePrueba { Contratos = [SinVincular()], RespuestaVinculo = Result.Fallo(VinculoTenantContratistaErrores.SinCoincidencia) };
        var cut = DetalleSinVincular(mediador);
        await AbrirVincularAsync(cut);
        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => cut.Find("[data-pieza=dialogo-vincular]").GetAttribute("data-fase").Should().Be("SinCoincidencia"));

        await cut.FindAll(".modal-pie button").First(b => b.TextContent.Trim() == "Cerrar").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=dialogo-vincular]").Should().BeEmpty());
        await AbrirVincularAsync(cut);

        cut.Find("[data-pieza=dialogo-vincular]").GetAttribute("data-fase").Should().Be("Confirmar");
        cut.Find(".modal-contenido h2").TextContent.Should().Be("¿Vincular este contrato?");
        cut.Find("[data-pieza=dialogo-vincular]").TextContent.Should().NotContain("no se puede vincular");
        BotonesDelPie(cut).Should().Equal("Cancelar", "Vincular contrato");
    }

    [Fact]
    public async Task Al_reabrir_el_dialogo_tras_un_error_no_arrastra_el_aviso_de_error()
    {
        var mediador = new MediadorDePrueba { Contratos = [SinVincular()], RespuestaVinculo = Result.Fallo(Error.Crear("X.Interno", "detalle tecnico interno")) };
        var cut = DetalleSinVincular(mediador);
        await AbrirVincularAsync(cut);
        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => cut.Find("[data-pieza=dialogo-vincular] [role=alert]"));

        await cut.FindAll(".modal-pie button").First(b => b.TextContent.Trim() == "Cancelar").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=dialogo-vincular]").Should().BeEmpty());
        await AbrirVincularAsync(cut);

        cut.FindAll("[data-pieza=dialogo-vincular] [role=alert]").Should().BeEmpty();
        cut.Find("[data-pieza=dialogo-vincular]").GetAttribute("data-fase").Should().Be("Confirmar");
    }

    [Fact]
    public void Los_textos_de_vincular_existen_en_es_y_en_ca_y_no_llevan_jerga_interna()
    {
        var recursos = new System.Resources.ResourceManager(typeof(TextosContratosAcceso));
        var es = System.Globalization.CultureInfo.GetCultureInfo("es-ES");
        var ca = System.Globalization.CultureInfo.GetCultureInfo("ca-ES");
        var claves = recursos.GetResourceSet(es, createIfNotExists: true, tryParents: true)!.Cast<System.Collections.DictionaryEntry>()
            .Select(e => (string)e.Key).Where(k => k.StartsWith("Vinc", StringComparison.Ordinal) || k.StartsWith("PasoPersonaFisica", StringComparison.Ordinal) || k.StartsWith("ToastVinculado", StringComparison.Ordinal)).ToList();

        claves.Should().HaveCountGreaterThan(30);
        foreach (var cultura in new[] { es, ca })
        {
            foreach (var clave in claves)
            {
                var texto = recursos.GetString(clave, cultura);
                texto.Should().NotBeNullOrWhiteSpace($"{clave} existe en {cultura.Name}");
                texto.Should().NotContainAny("Tenant", "TCE", "TEC", "Inbound", "Outbound");
            }
        }

        var enCa = recursos.GetResourceSet(ca, createIfNotExists: true, tryParents: false)!.Cast<System.Collections.DictionaryEntry>().Select(e => (string)e.Key).ToHashSet();
        enCa.Should().Contain(claves, "cada clave de vincular está también en ca-ES y no cae al texto en español");
        recursos.GetString("VincBotonVincular", ca).Should().Be("Vincular contracte");
        recursos.GetString("VincCifModificado", ca).Should().Contain("l'Empresa contractista");
        recursos.GetString("VincCifRecargar", ca).Should().Contain("l'Empresa contractista");
    }

    // ------------------------------------------------------------ DNI o NIE: no se busca la cuenta (B-07, «Autónomos»)

    private const string Dni = "12345678Z";

    private static IReadOnlyList<string> BotonesDeLaCabecera(IRenderedComponent<ContratoAccesoDetalle> cut) =>
        cut.FindAll(".cabecera-identidad-acciones button").Select(b => b.TextContent.Trim()).ToList();

    [Theory]
    [InlineData(EstadoContratoAcceso.PendienteDeConfirmar, false, Dni)]
    [InlineData(EstadoContratoAcceso.PendienteDeConfirmar, true, Dni)]
    [InlineData(EstadoContratoAcceso.Activo, false, Dni)]
    [InlineData(EstadoContratoAcceso.Activo, true, Dni)]
    [InlineData(EstadoContratoAcceso.Suspendido, true, Dni)]
    [InlineData(EstadoContratoAcceso.PendienteDeConfirmar, false, "X1234567L")]
    [InlineData(EstadoContratoAcceso.Activo, true, "X1234567L")]
    [InlineData(EstadoContratoAcceso.Suspendido, true, "X1234567L")]
    public void Con_DNI_o_NIE_la_cabecera_solo_pierde_Vincular_contrato(EstadoContratoAcceso estado, bool empezado, string documento)
    {
        var mediador = new MediadorDePrueba { Contratos = [Contrato(estado, fin: FinFuturo, inicio: InicioDelContrato(empezado), vinculado: false)] };
        var conCif = BotonesDeLaCabecera(DetalleSinVincular(mediador));
        mediador.CifEmpresaContratista = documento;

        var cut = Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));

        conCif.Should().Contain("Vincular contrato");
        BotonesDeLaCabecera(cut).Should().Equal(conCif.Where(b => b != "Vincular contrato"));
        cut.Find("[data-pieza=datos-contrato]").TextContent.Should().Contain("Sin vincular");
        if (conCif.Contains("Renovar"))
            cut.Find("button.boton-primario").TextContent.Trim().Should().Be("Renovar");
    }

    [Theory]
    [InlineData("12345678Z")]
    [InlineData("12.345.678-z")]
    [InlineData("X1234567L")]
    public async Task Con_DNI_o_NIE_se_ofrece_la_invitacion_y_nunca_se_envia_un_vinculo(string documento)
    {
        var mediador = ConInvitacion(new(null, null, false, true, Habilitada: true));
        mediador.CifEmpresaContratista = documento;
        mediador.Referencia = new ContratoReferenciaVinculoDto(Guid.NewGuid(), CentroId, new DateOnly(2026, 1, 1), null);
        var cut = DetalleSinVincular(mediador);

        var tarjeta = cut.Find("[data-pieza=vinculo-contrato]");
        tarjeta.TextContent.Should().Contain("Con un DNI o NIE, TALVEG no busca la cuenta. Puedes enviar a Montajes Moncayo S.L. una invitación al alta.");
        await AbrirInvitacionAsync(cut);
        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<InvitarAlAltaTecCommand>().Should().ContainSingle();
        mediador.Enviadas.OfType<VincularTenantContratistaCommand>().Should().BeEmpty();
        mediador.Enviadas.OfType<VincularComoEnContratoCommand>().Should().BeEmpty();
    }

    [Theory]
    [InlineData(Roles.Consulta, true)]
    [InlineData(Roles.GestorCae, false)]
    public void Con_DNI_y_sin_poder_invitar_el_texto_no_promete_ni_el_vinculo_ni_la_invitacion(string rol, bool invitacionEnviable)
    {
        this.ConRolDeEscritura(rol);
        var mediador = new MediadorDePrueba { Contratos = [SinVincular()], CifEmpresaContratista = Dni };
        if (invitacionEnviable)
            mediador.LeerInvitacionAsync = _ => Task.FromResult<EstadoInvitacionAltaTecDto?>(new(null, null, false, true, Habilitada: true));
        var cut = DetalleSinVincular(mediador);

        var tarjeta = cut.Find("[data-pieza=vinculo-contrato]").TextContent;
        tarjeta.Should().Contain("Con un DNI o NIE, TALVEG no busca la cuenta.")
            .And.NotContainAny("Puedes enviar", "Lo vincula un Gestor CAE", "Hasta que lo vincules");
    }

    [Fact]
    public async Task Si_el_CIF_pasa_a_ser_un_DNI_con_el_dialogo_abierto_no_se_puede_confirmar()
    {
        var mediador = new MediadorDePrueba { Contratos = [SinVincular()], RespuestaVinculo = Result.Fallo(VinculoTenantContratistaErrores.CifModificado) };
        var cut = DetalleSinVincular(mediador);
        await AbrirVincularAsync(cut);
        mediador.CifEmpresaContratista = Dni;

        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Find("[data-pieza=dialogo-vincular] [role=alert]").TextContent.Should().Be("Con un DNI o NIE, TALVEG no busca la cuenta."));
        PrincipalDelDialogo(cut).HasAttribute("disabled").Should().BeTrue();
        cut.FindAll("[data-pieza=confirma-cuenta]").Should().BeEmpty();
        mediador.Enviadas.OfType<VincularTenantContratistaCommand>().Should().ContainSingle();
    }

    [Theory]
    [InlineData(null, true, "Invita a Montajes Moncayo S.L. a solicitar el alta. Si ya tiene cuenta, vuelve a intentarlo más tarde.")]
    [InlineData(EstadoInvitacionAltaTecInbound.Enviada, false, "Se ha enviado la invitación al alta.")]
    public async Task Sin_coincidencia_invita_solo_si_se_puede_enviar_y_si_no_dice_el_estado(
        EstadoInvitacionAltaTecInbound? estado, bool puedeEnviar, string esperado)
    {
        var mediador = ConInvitacion(new(estado, estado is null ? null : Guid.NewGuid(), false, puedeEnviar, Habilitada: true));
        mediador.RespuestaVinculo = Result.Fallo(VinculoTenantContratistaErrores.SinCoincidencia);
        var cut = DetalleSinVincular(mediador);
        await AbrirVincularAsync(cut);

        await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Find("[data-pieza=dialogo-vincular]").GetAttribute("data-fase").Should().Be("SinCoincidencia"));
        cut.Find("[data-pieza=dialogo-vincular] p:not(.inbound-aviso)").TextContent.Should().Be(esperado);
    }

    // ------------------------------------------------------------ Alta (tarjetas 1 a 3)

    [Fact]
    public async Task El_alta_va_en_tres_pasos_y_declara_lo_que_llega_mas_adelante()
    {
        var mediador = new MediadorDePrueba { NucleoSinAmbitoInbound = true };
        var cut = await AbrirAltaAsync(mediador);

        cut.Markup.Should().Contain("Dar de alta un contrato de acceso");
        cut.Markup.Should().Contain("Empresa contratista").And.Contain("Requisitos y control");
        HayBotonGuardar(cut).Should().BeFalse("se da de alta en el último paso");
        cut.FindAll("[data-pieza=datos-que-ya-tienes]").Should().BeEmpty("sin Empresa contratista elegida no hay datos que enseñar");

        await RellenarAltaAsync(cut, "Ana Pérez", "ana@example.com");

        cut.Markup.Should().Contain("Tipo de contrato").And.Contain("Límites");
        mediador.Enviadas.OfType<ObtenerCentrosParaAltaContratoAccesoQuery>().Should().ContainSingle();
        mediador.Enviadas.OfType<ObtenerCentrosParaSelectorQuery>().Should().BeEmpty();
        cut.Find("[data-pieza=centros]").TextContent.Should().Contain("Planta Zaragoza Norte");
        cut.FindAll("[data-pieza=contrato-general-del-centro]").Should().BeEmpty();
        cut.Find("[data-pieza=aviso-que-entra]").TextContent.Should().Contain("Próximamente");
        HayBotonGuardar(cut).Should().BeFalse();

        await IrARequisitosAsync(cut);
        cut.Find("[data-pieza=requisitos-del-alta]").Should().NotBeNull();
        HayBotonGuardar(cut).Should().BeTrue();
    }

    [Fact]
    public async Task Sin_Empresa_contratista_ni_contacto_no_se_continua_y_cada_campo_dice_lo_que_falta()
    {
        var cut = await AbrirAltaAsync();

        await BotonPie(cut, "Continuar al contrato").ClickAsync(new MouseEventArgs());

        cut.Markup.Should().Contain("Elige la Empresa contratista.").And.Contain("Escribe la persona de contacto.").And.Contain("Escribe un correo completo.");
        cut.Markup.Should().NotContain("Tipo de contrato");
    }

    [Fact]
    public async Task Sin_Centro_ni_fecha_de_inicio_no_se_llega_a_los_requisitos()
    {
        var cut = await AbrirAltaAsync();
        await ElegirEmpresaDelAltaAsync(cut, EmpresaId);
        await EscribirContactoAsync(cut, 0, "Ana Pérez");
        await EscribirContactoAsync(cut, 1, "ana@example.com");
        await BotonPie(cut, "Continuar al contrato").ClickAsync(new MouseEventArgs());

        await BotonPie(cut, "Revisar requisitos").ClickAsync(new MouseEventArgs());

        cut.Markup.Should().Contain("Elige al menos un Centro.").And.Contain("Escribe una fecha: dd/mm/aaaa.");
        cut.FindAll("[data-pieza=requisitos-del-alta]").Should().BeEmpty();
    }

    private static async Task ElegirEmpresaDelAltaAsync(IRenderedComponent<ContratosAccesoLista> cut, Guid empresaId)
    {
        await cut.Find(".drawer-superposicion .csa-disparador").ClickAsync(new MouseEventArgs());
        await cut.Find($".drawer-superposicion li[role=option][data-valor='{empresaId}']").ClickAsync(new MouseEventArgs());
    }

    private static async Task<IReadOnlyList<string>> EmpresasDelAltaAsync(IRenderedComponent<ContratosAccesoLista> cut)
    {
        await cut.Find(".drawer-superposicion .csa-disparador").ClickAsync(new MouseEventArgs());
        return [.. cut.FindAll(".drawer-superposicion li[role=option] .csa-texto").Select(o => string.Join(' ', o.ChildNodes.Select(n => n.TextContent.Trim()).Where(t => t.Length > 0)))];
    }

    private async Task<IRenderedComponent<ContratosAccesoLista>> AbrirAltaAsync(MediadorDePrueba? mediador = null)
    {
        Preparar(mediador ?? new MediadorDePrueba());
        var cut = Cargada(Render<ContratosAccesoLista>());
        await cut.FindAll("button").First(b => b.TextContent.Trim() == "Dar de alta contrato").ClickAsync(new MouseEventArgs());
        return Cargada(cut);
    }

    private static bool HayBotonGuardar(IRenderedComponent<ContratosAccesoLista> cut) =>
        cut.FindAll(".drawer-pie button").Any(b => b.TextContent.Trim().StartsWith("Dar de alta", StringComparison.Ordinal)
            || b.TextContent.Trim() == "Asignar Empresa contratista");

    // Del paso 2 completo al paso 3, con los requisitos de cada Centro ya leídos.
    private static async Task IrARequisitosAsync(IRenderedComponent<ContratosAccesoLista> cut)
    {
        await BotonPie(cut, "Revisar requisitos").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() =>
        {
            cut.FindAll("[data-pieza=requisitos-del-alta]").Should().ContainSingle();
            cut.FindAll(".esqueleto-lista").Should().BeEmpty();
        }, TimeSpan.FromSeconds(5));
    }

    // El paso 3 se acepta sin tocar nada: del paso 2 al alta.
    private static async Task DarDeAltaAsync(IRenderedComponent<ContratosAccesoLista> cut, string boton = "Dar de alta contrato")
    {
        await IrARequisitosAsync(cut);
        await BotonPie(cut, boton).ClickAsync(new MouseEventArgs());
    }

    private static AngleSharp.Dom.IElement BotonAltaEmpresa(IRenderedComponent<ContratosAccesoLista> cut) =>
        cut.FindAll("[data-pieza=alta-empresa-contratista] button").Single(b => b.TextContent.Trim() == "Dar de alta Empresa contratista");

    // CampoTexto notifica con debounce; perder el foco vuelca el valor ya (el patrón de AltaGuiadaDesenlacesParcialesTests).
    private static async Task EscribirEnAltaEmpresaAsync(IRenderedComponent<ContratosAccesoLista> cut, int indice, string valor)
    {
        // Con Empresas contratistas en la lista, el formulario se abre a petición.
        if (cut.FindAll("[data-pieza=abrir-alta-empresa] button").FirstOrDefault() is { } abrir)
            await abrir.ClickAsync(new MouseEventArgs());
        await cut.FindAll("[data-pieza=alta-empresa-contratista] input")[indice].InputAsync(new ChangeEventArgs { Value = valor });
        await cut.FindAll("[data-pieza=alta-empresa-contratista] input")[indice]
            .BlurAsync(new Microsoft.AspNetCore.Components.Web.FocusEventArgs());
    }

    [Fact]
    public async Task El_paso_1_lista_las_Empresas_contratistas_del_Tenant_y_ofrece_darlas_de_alta_sin_Proximamente()
    {
        var cut = await AbrirAltaAsync();

        cut.Find(".drawer-superposicion .csa-disparador").TextContent.Trim().Should().Be("Elige una Empresa contratista");
        (await EmpresasDelAltaAsync(cut)).Should().Equal("Montajes Moncayo S.L. B12345674");
        await cut.Find(".drawer-superposicion .csa-disparador").ClickAsync(new MouseEventArgs());
        cut.FindAll("[data-pieza=alta-empresa-contratista]").Should().BeEmpty("se abre a petición");
        await cut.Find("[data-pieza=abrir-alta-empresa] button").ClickAsync(new MouseEventArgs());
        var alta = cut.Find("[data-pieza=alta-empresa-contratista]");
        alta.TextContent.Should().Contain("CIF o NIF").And.Contain("Razón social");
        alta.TextContent.Should().NotContain("Próximamente");
        BotonAltaEmpresa(cut).TextContent.Trim().Should().Be("Dar de alta Empresa contratista");
    }

    // B-06 (DECISION_LOG 2026-11-13; tarjeta 1, «Contacto de la Empresa contratista»): nombre y correo, obligatorios siempre.
    private static async Task EscribirContactoAsync(IRenderedComponent<ContratosAccesoLista> cut, int indice, string valor)
    {
        await cut.FindAll("[data-pieza=contacto-contratista] input")[indice].InputAsync(new ChangeEventArgs { Value = valor });
        await cut.FindAll("[data-pieza=contacto-contratista] input")[indice]
            .BlurAsync(new Microsoft.AspNetCore.Components.Web.FocusEventArgs());
    }

    [Fact]
    public async Task El_paso_1_pide_el_contacto_de_la_Empresa_contratista()
    {
        var cut = await AbrirAltaAsync();

        var contacto = cut.Find("[data-pieza=contacto-contratista]");
        contacto.GetAttribute("aria-label").Should().Be("Contacto de la Empresa contratista");
        contacto.TextContent.Should().Contain("Persona de contacto de este contrato").And.Contain("Correo del contacto")
            .And.Contain("El alta del contrato no envía ninguna invitación");
        contacto.QuerySelectorAll("input").Should().HaveCount(2);
        contacto.QuerySelectorAll("input")[1].GetAttribute("type").Should().Be("email");
    }

    // Empresa contratista y contacto en el paso 1; Centro y fecha de inicio en el paso 2. Deja el cajón en el paso 2.
    private static async Task RellenarAltaAsync(IRenderedComponent<ContratosAccesoLista> cut, string nombre, string correo)
    {
        await ElegirEmpresaDelAltaAsync(cut, EmpresaId);
        if (nombre.Length > 0)
            await EscribirContactoAsync(cut, 0, nombre);
        if (correo.Length > 0)
            await EscribirContactoAsync(cut, 1, correo);
        await BotonPie(cut, "Continuar al contrato").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Tipo de contrato"), TimeSpan.FromSeconds(5));
        await MarcarCentroAsync(cut, CentroId);
        // CampoFecha aplica la fecha al teclearla entera (dd/mm/aaaa), como en AccionCenterTests.
        await cut.FindAll("input[data-campo-fecha]")[0].InputAsync(new ChangeEventArgs { Value = "01/12/2026" });
    }

    [Theory]
    [InlineData("Javier Lacasa Pérez", "")]
    [InlineData("", "administracion@montajesmoncayo.example")]
    [InlineData("Javier Lacasa Pérez", "no-es-un-correo")]
    public async Task Sin_el_contacto_entero_y_valido_no_se_pasa_del_paso_1(string nombre, string correo)
    {
        var cut = await AbrirAltaAsync();
        await ElegirEmpresaDelAltaAsync(cut, EmpresaId);
        await EscribirContactoAsync(cut, 0, nombre);
        await EscribirContactoAsync(cut, 1, correo);

        await BotonPie(cut, "Continuar al contrato").ClickAsync(new MouseEventArgs());

        cut.Markup.Should().NotContain("Tipo de contrato");
        cut.FindAll("[data-pieza=contacto-contratista] .campo-mensaje-error").Should().ContainSingle("solo falta una parte del contacto");
    }

    [Fact]
    public async Task Un_correo_del_contacto_rechazado_al_dar_de_alta_vuelve_al_paso_1_con_el_error_en_el_campo()
    {
        var mediador = new MediadorDePrueba
        {
            RespuestaCrear = _ => throw new FluentValidation.ValidationException(
                [new FluentValidation.Results.ValidationFailure(nameof(CrearContratoAccesoCommand.ContactoCorreo), "Introduce un correo electrónico válido.")]),
        };
        var cut = await AbrirAltaAsync(mediador);
        await RellenarAltaAsync(cut, "Javier Lacasa Pérez", "administracion@montajesmoncayo.example");

        await DarDeAltaAsync(cut);

        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=contacto-contratista]").Should().ContainSingle("el error es del paso 1"), TimeSpan.FromSeconds(5));
        cut.Find("[data-pieza=contacto-contratista]").TextContent.Should().Contain("Introduce un correo electrónico válido.");
    }

    [Fact]
    public async Task Dar_de_alta_el_contrato_envia_el_contacto_recortado()
    {
        var mediador = new MediadorDePrueba();
        var cut = await AbrirAltaAsync(mediador);
        await RellenarAltaAsync(cut, "  Javier Lacasa Pérez ", " administracion@montajesmoncayo.example ");

        await DarDeAltaAsync(cut);

        cut.WaitForAssertion(() => mediador.Enviadas.OfType<CrearContratoAccesoCommand>().Should().ContainSingle(), TimeSpan.FromSeconds(5));
        var comando = mediador.Enviadas.OfType<CrearContratoAccesoCommand>().Single();
        comando.ContactoNombre.Should().Be("Javier Lacasa Pérez");
        comando.ContactoCorreo.Should().Be("administracion@montajesmoncayo.example");
        comando.EmpresaContratistaId.Should().Be(EmpresaId);
        comando.CentroId.Should().Be(CentroId);
        comando.ClienteEmpresarialId.Should().Be(ClienteId);
        comando.Nombre.Should().BeNull();
        comando.ComoContratoGeneral.Should().BeFalse();
        comando.AsignarAContratoGeneralId.Should().BeNull();
        comando.Requisitos.Should().BeEquivalentTo(new RequisitosDelAlta(), "el paso 3 se aceptó sin tocar nada");
        mediador.Enviadas.OfType<CrearContratosAccesoCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Los_Centros_de_otro_Cliente_empresarial_no_se_mezclan_en_la_misma_alta()
    {
        var otroCentro = Guid.NewGuid();
        var otroClienteEmpresarial = Guid.NewGuid();
        var mediador = new MediadorDePrueba
        {
            CentrosAlta =
            [
                new(CentroId, "Planta norte", ClienteId, "Logística Delta"),
                new(CentroSurId, "Planta sur", ClienteId, "Logística Delta"),
                new(otroCentro, "Nave", otroClienteEmpresarial, "Otra Empresa"),
            ],
        };
        var cut = await AbrirAltaAsync(mediador);
        await RellenarAltaAsync(cut, "Ana Pérez", "ana@example.com");
        var espera = TimeSpan.FromSeconds(5);
        await MarcarSurAsync(cut);
        cut.Find("[role=dialog]").TextContent.Should().Contain("Se crearán 2 contratos");
        CasillaCentro(cut, otroCentro).HasAttribute("disabled").Should().BeTrue("es de otro Cliente");
        CasillaCentro(cut, CentroSurId).HasAttribute("disabled").Should().BeFalse();

        await MarcarCentroAsync(cut, CentroId, false);
        await MarcarCentroAsync(cut, CentroSurId, false);
        CasillaCentro(cut, otroCentro).HasAttribute("disabled").Should().BeFalse("sin Centros elegidos se puede empezar por cualquiera");
        await MarcarCentroAsync(cut, otroCentro);
        await DarDeAltaAsync(cut);
        cut.WaitForAssertion(() => mediador.Enviadas.OfType<CrearContratoAccesoCommand>().Should()
            .ContainSingle(c => c.CentroId == otroCentro && c.ClienteEmpresarialId == otroClienteEmpresarial), espera);
        mediador.Enviadas.OfType<CrearContratosAccesoCommand>().Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_varios_Centros_del_mismo_Cliente_empresarial_envia_una_sola_alta_y_explica_el_resultado(bool falla)
    {
        var mediador = new MediadorDePrueba
        {
            CentrosAlta =
            [
                new(CentroId, "Planta norte", ClienteId, "Logística Delta"),
                new(CentroSurId, "Planta sur", ClienteId, "Logística Delta"),
                new(Guid.NewGuid(), "Planta ajena", Guid.NewGuid(), "Otra Empresa"),
            ],
            RespuestaAgrupada = falla
                ? Result.Fallo<int>(Error.Crear("ContratoAcceso.AltaAgrupada.1", "Error de prueba"))
                : Result.Exito(2),
        };
        var cut = await AbrirAltaAsync(mediador);
        await RellenarAltaAsync(cut, " Ana Pérez ", " ana@example.com ");
        var espera = TimeSpan.FromSeconds(5);
        await MarcarSurAsync(cut);
        cut.Find("[role=dialog]").TextContent.Should().Contain("Se crearán 2 contratos");
        var lecturas = mediador.Enviadas.OfType<ObtenerContratosAccesoQuery>().Count();
        await DarDeAltaAsync(cut, "Dar de alta 2 contratos");

        cut.WaitForAssertion(() => mediador.Enviadas.OfType<CrearContratosAccesoCommand>().Should().ContainSingle(), espera);
        var comando = mediador.Enviadas.OfType<CrearContratosAccesoCommand>().Single();
        comando.CentroIds.Should().Equal(CentroId, CentroSurId);
        comando.Primero.ClienteEmpresarialId.Should().Be(ClienteId);
        comando.Primero.EmpresaContratistaId.Should().Be(EmpresaId);
        comando.Primero.ContactoNombre.Should().Be("Ana Pérez");
        comando.Primero.ContactoCorreo.Should().Be("ana@example.com");
        mediador.Enviadas.OfType<CrearContratoAccesoCommand>().Should().BeEmpty();
        if (falla)
        {
            cut.WaitForAssertion(() => cut.Find("[role=dialog]").TextContent.Should()
                .Contain("«Planta sur»").And.Contain("No se ha creado ningún contrato"), espera);
            mediador.Enviadas.OfType<ObtenerContratosAccesoQuery>().Should().HaveCount(lecturas);
            return;
        }

        cut.WaitForAssertion(() =>
        {
            cut.FindAll("[role=dialog]").Should().BeEmpty();
            mediador.Enviadas.OfType<ObtenerContratosAccesoQuery>().Count().Should().BeGreaterThan(lecturas);
            Services.GetRequiredService<ToastService>().Mensajes.Should()
                .Contain(m => m.Mensaje == "Se han dado de alta 2 contratos de acceso.");
        }, espera);
        mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Should().BeEmpty();
    }

    private static CentroParaAltaContratoAccesoDto[] DosCentros() =>
    [
        new(CentroId, "Planta norte", ClienteId, "Logística Delta"),
        new(CentroSurId, "Planta sur", ClienteId, "Logística Delta"),
    ];

    private static AngleSharp.Dom.IElement CasillaCentro(IRenderedComponent<ContratosAccesoLista> cut, Guid centroId) =>
        cut.Find($"input[data-centro='{centroId}']");

    private static Task MarcarCentroAsync(IRenderedComponent<ContratosAccesoLista> cut, Guid centroId, bool marcado = true) =>
        CasillaCentro(cut, centroId).ChangeAsync(new ChangeEventArgs { Value = marcado });

    private static Task MarcarSurAsync(IRenderedComponent<ContratosAccesoLista> cut) => MarcarCentroAsync(cut, CentroSurId);

    // Invoca el formulario sin pasar por la deshabilitación del botón ni por la guarda de DrawerFormulario.
    private static Task ForzarGuardadoAltaAsync(IRenderedComponent<ContratosAccesoLista> cut) =>
        cut.InvokeAsync(() => cut.FindComponent<AltaContratoAccesoDrawer>().FindComponent<DrawerFormulario>().Instance.OnGuardar.InvokeAsync());

    [Fact]
    public async Task El_rechazo_comun_del_alta_agrupada_conserva_las_dos_posibilidades_sin_senalar_un_Centro()
    {
        var cut = await AbrirAltaAsync(new MediadorDePrueba
        {
            CentrosAlta = DosCentros(),
            RespuestaAgrupada = Result.Fallo<int>(Error.Crear("ContratoAcceso.CentroNoEncontrado", "Error de prueba")),
        });
        await RellenarAltaAsync(cut, "Ana Pérez", "ana@example.com");
        await MarcarSurAsync(cut);
        await DarDeAltaAsync(cut, "Dar de alta 2 contratos");

        cut.WaitForAssertion(() => cut.Find("[role=dialog]").TextContent.Should()
            .Contain("No encontramos el Centro de trabajo o la Empresa contratista seleccionados.")
            .And.NotContain("«Planta"), TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task El_maximo_cuenta_el_primer_Centro_y_al_superarlo_avisa_deshabilita_y_rechaza_el_envio()
    {
        const int maximo = CrearContratosAccesoCommand.MaximoCentros;
        var adicionales = Enumerable.Range(1, maximo).Select(i =>
            new CentroParaAltaContratoAccesoDto(Guid.NewGuid(), $"Nave {i}", ClienteId, "Logística Delta")).ToArray();
        var mediador = new MediadorDePrueba
        {
            CentrosAlta = [new(CentroId, "Planta norte", ClienteId, "Logística Delta"), .. adicionales],
        };
        var cut = await AbrirAltaAsync(mediador);
        await RellenarAltaAsync(cut, "Ana Pérez", "ana@example.com");
        foreach (var centro in adicionales[..^1])
            await MarcarCentroAsync(cut, centro.Id);

        var aviso = $"Puedes elegir hasta {maximo} Centros por alta.";
        cut.Find("[role=dialog]").TextContent.Should().NotContain(aviso);
        BotonPie(cut, "Revisar requisitos").HasAttribute("disabled").Should().BeFalse();
        await MarcarCentroAsync(cut, adicionales[^1].Id);
        cut.Find("[role=dialog] .campo-mensaje-error[aria-live=polite]").TextContent.Should().Contain(aviso);
        BotonPie(cut, "Revisar requisitos").HasAttribute("disabled").Should().BeTrue();
        await ForzarGuardadoAltaAsync(cut);
        mediador.Enviadas.OfType<CrearContratosAccesoCommand>().Should().BeEmpty();
        mediador.Enviadas.OfType<CrearContratoAccesoCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Al_reabrir_el_alta_no_quedan_Centros_marcados_del_envio_anterior()
    {
        var mediador = new MediadorDePrueba { CentrosAlta = DosCentros() };
        var cut = await AbrirAltaAsync(mediador);
        await RellenarAltaAsync(cut, "Ana Pérez", "ana@example.com");
        await MarcarSurAsync(cut);
        await DarDeAltaAsync(cut, "Dar de alta 2 contratos");
        cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().BeEmpty(), TimeSpan.FromSeconds(5));

        await BotonPie(cut, "Dar de alta contrato").ClickAsync(new MouseEventArgs());
        Cargada(cut);
        await RellenarAltaAsync(cut, "Ana Pérez", "ana@example.com");
        cut.FindAll("input[data-centro][checked]").Should().ContainSingle().Which.GetAttribute("data-centro").Should().Be(CentroId.ToString());
        await DarDeAltaAsync(cut);
        mediador.Enviadas.OfType<CrearContratosAccesoCommand>().Should().ContainSingle();
        mediador.Enviadas.OfType<CrearContratoAccesoCommand>().Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_confirmacion_incierta_recarga_la_lista_y_bloquea_el_reenvio_del_formulario(bool agrupada)
    {
        var mediador = new MediadorDePrueba { CentrosAlta = DosCentros(), ConfirmacionAltaIncierta = true };
        var cut = await AbrirAltaAsync(mediador);
        await RellenarAltaAsync(cut, "Ana Pérez", "ana@example.com");
        if (agrupada)
            await MarcarSurAsync(cut);
        var boton = agrupada ? "Dar de alta 2 contratos" : "Dar de alta contrato";
        await IrARequisitosAsync(cut);
        var lecturas = mediador.Enviadas.OfType<ObtenerContratosAccesoQuery>().Count();
        await BotonPie(cut, boton).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() =>
        {
            mediador.Enviadas.OfType<ObtenerContratosAccesoQuery>().Count().Should().BeGreaterThan(lecturas);
            cut.Find("[role=dialog]").TextContent.Should().Contain("No se ha podido confirmar el alta");
            BotonPie(cut, boton).HasAttribute("disabled").Should().BeTrue();
        }, TimeSpan.FromSeconds(5));
        await ForzarGuardadoAltaAsync(cut);
        mediador.Enviadas.OfType<CrearContratoAccesoCommand>().Should().HaveCount(agrupada ? 0 : 1);
        mediador.Enviadas.OfType<CrearContratosAccesoCommand>().Should().HaveCount(agrupada ? 1 : 0);

        // El COMMIT se hace visible después de la primera recarga, mientras el cajón sigue abierto.
        var primero = SinVincular();
        mediador.Contratos = agrupada
            ? [primero, primero with { Id = Guid.NewGuid(), CentroId = CentroSurId }]
            : [primero];
        await cut.Find(".drawer-cerrar").ClickAsync(new MouseEventArgs());
        await BotonPie(cut, "Descartar cambios").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() =>
        {
            cut.FindAll("[role=dialog]").Should().BeEmpty();
            cut.FindAll("tbody tr").Select(f => f.GetAttribute("data-contrato"))
                .Should().BeEquivalentTo(mediador.Contratos.Select(c => c.Id.ToString()));
        }, TimeSpan.FromSeconds(5));
    }

    // Revisión Codex 6.3 de la PR #528: el contacto es de la Empresa contratista elegida. Si se cambia por otra, el nombre y el
    // correo escritos para la anterior se vacían, también cuando la nueva se da de alta o se reutiliza por su CIF y el cajón
    // continúa solo al paso 2; si no, el contrato de la nueva se guardaría con la persona de contacto de la anterior.
    // CampoTexto no repinta el atributo value con lo tecleado (solo cuando el padre cambia el valor por su cuenta), así que el
    // marcado no dice qué contacto tiene el cajón: lo dicen el paso 1, que no deja continuar sin el contacto completo, y el
    // comando que se envía.
    // Del paso en que esté al paso 2 con Centro y fecha de inicio: todo lo obligatorio del alta, salvo quizá el contacto.
    private static async Task CompletarPaso2Async(IRenderedComponent<ContratosAccesoLista> cut)
    {
        if (!cut.Markup.Contains("Tipo de contrato", StringComparison.Ordinal))
        {
            await BotonPie(cut, "Continuar al contrato").ClickAsync(new MouseEventArgs());
            cut.WaitForAssertion(() => cut.Markup.Should().Contain("Tipo de contrato"), TimeSpan.FromSeconds(5));
        }
        await MarcarCentroAsync(cut, CentroId);
        await cut.FindAll("input[data-campo-fecha]")[0].InputAsync(new ChangeEventArgs { Value = "01/12/2026" });
    }

    [Fact]
    public async Task Cambiar_de_Empresa_contratista_en_el_selector_vacia_el_contacto_de_la_anterior()
    {
        var mediador = new MediadorDePrueba
        {
            EmpresasContratistas =
            [
                new EmpresaContratistaOpcionDto(EmpresaId, "Montajes Moncayo S.L.", "B12345674"),
                new EmpresaContratistaOpcionDto(EmpresaNuevaId, "Andamios Aragón S.L.", "B10380186"),
            ],
        };
        var cut = await AbrirAltaAsync(mediador);
        await ElegirEmpresaDelAltaAsync(cut, EmpresaId);
        await EscribirContactoAsync(cut, 0, "Javier Lacasa Pérez");
        await EscribirContactoAsync(cut, 1, "administracion@montajesmoncayo.example");

        await ElegirEmpresaDelAltaAsync(cut, EmpresaNuevaId);
        await BotonPie(cut, "Continuar al contrato").ClickAsync(new MouseEventArgs());

        cut.FindAll("[data-pieza=contacto-contratista] .campo-mensaje-error").Should().HaveCount(2,
            "el contacto de Montajes Moncayo no pasa a Andamios Aragón: falta el de la Empresa contratista elegida");

        await EscribirContactoAsync(cut, 0, "Lucía Andrés Gil");
        await EscribirContactoAsync(cut, 1, "lucia@andamiosaragon.example");
        await CompletarPaso2Async(cut);
        await DarDeAltaAsync(cut);

        cut.WaitForAssertion(() => mediador.Enviadas.OfType<CrearContratoAccesoCommand>().Should().ContainSingle(), TimeSpan.FromSeconds(5));
        var comando = mediador.Enviadas.OfType<CrearContratoAccesoCommand>().Single();
        comando.EmpresaContratistaId.Should().Be(EmpresaNuevaId);
        comando.ContactoNombre.Should().Be("Lucía Andrés Gil");
        comando.ContactoCorreo.Should().Be("lucia@andamiosaragon.example");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dar_de_alta_o_reutilizar_otra_Empresa_contratista_por_su_CIF_vacia_el_contacto_de_la_anterior(bool reutilizada)
    {
        var mediador = new MediadorDePrueba
        {
            RespuestaAltaEmpresa = Result.Exito(
                new EmpresaContratistaDadaDeAlta(EmpresaNuevaId, "Andamios Aragón S.L.", "B10380186", Reutilizada: reutilizada)),
        };
        var cut = await AbrirAltaAsync(mediador);
        await ElegirEmpresaDelAltaAsync(cut, EmpresaId);
        await EscribirContactoAsync(cut, 0, "Javier Lacasa Pérez");
        await EscribirContactoAsync(cut, 1, "administracion@montajesmoncayo.example");

        await EscribirEnAltaEmpresaAsync(cut, 0, "B10380186");
        await EscribirEnAltaEmpresaAsync(cut, 1, "Andamios Aragón S.L.");
        await cut.CompletarActividadYPrevencionAsync();
        cut.WaitForAssertion(() => BotonAltaEmpresa(cut).HasAttribute("disabled").Should().BeFalse(), TimeSpan.FromSeconds(5));
        await BotonAltaEmpresa(cut).ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=alta-empresa-contratista]").Should().BeEmpty("el formulario se cierra"), TimeSpan.FromSeconds(5));
        cut.Markup.Should().NotContain("Tipo de contrato", "sin contacto no continúa solo");
        await BotonPie(cut, "Continuar al contrato").ClickAsync(new MouseEventArgs());

        cut.FindAll("[data-pieza=contacto-contratista] .campo-mensaje-error").Should().HaveCount(2,
            "el contacto de Montajes Moncayo no pasa a Andamios Aragón: falta el de la Empresa contratista elegida");
        cut.Find(".drawer-superposicion .csa-disparador").TextContent.Trim().Should().Be("Andamios Aragón S.L.");
    }

    [Fact]
    public async Task El_contacto_escrito_antes_de_elegir_la_Empresa_contratista_se_conserva_al_elegirla()
    {
        var mediador = new MediadorDePrueba();
        var cut = await AbrirAltaAsync(mediador);
        await EscribirContactoAsync(cut, 0, "Javier Lacasa Pérez");
        await EscribirContactoAsync(cut, 1, "administracion@montajesmoncayo.example");

        await ElegirEmpresaDelAltaAsync(cut, EmpresaId);
        await CompletarPaso2Async(cut);
        await DarDeAltaAsync(cut);

        cut.WaitForAssertion(() => mediador.Enviadas.OfType<CrearContratoAccesoCommand>().Should().ContainSingle(), TimeSpan.FromSeconds(5));
        var comando = mediador.Enviadas.OfType<CrearContratoAccesoCommand>().Single();
        comando.EmpresaContratistaId.Should().Be(EmpresaId);
        comando.ContactoNombre.Should().Be("Javier Lacasa Pérez", "no había otra Empresa contratista elegida de la que fuera");
        comando.ContactoCorreo.Should().Be("administracion@montajesmoncayo.example");
    }

    [Fact]
    public void Los_textos_del_contacto_estan_en_es_y_ca_sin_jerga_interna()
    {
        var recursos = new System.Resources.ResourceManager(typeof(TextosContratosAcceso));
        string[] claves = ["AltaContactoTitulo", "AltaContactoNombre", "AltaContactoCorreo", "AltaContactoAyuda"];
        foreach (var cultura in new[] { System.Globalization.CultureInfo.GetCultureInfo("es-ES"), System.Globalization.CultureInfo.GetCultureInfo("ca-ES") })
        {
            foreach (var clave in claves)
            {
                var texto = recursos.GetString(clave, cultura);
                texto.Should().NotBeNullOrWhiteSpace($"{clave} existe en {cultura.Name}");
                texto.Should().NotContainAny("Tenant", "TCE", "TEC", "Inbound", "Outbound");
            }
        }

        recursos.GetString("AltaContactoNombre", System.Globalization.CultureInfo.GetCultureInfo("ca-ES")).Should().Be("Persona de contacte d'aquest contracte");
        // Dar de alta el contrato no envía ningún correo: la ayuda del campo no lo puede prometer.
        recursos.GetString("AltaContactoAyuda", System.Globalization.CultureInfo.GetCultureInfo("es-ES")).Should().Contain("no envía ninguna invitación");
    }

    // Revisión Codex 6.3 de la PR #528: GetString(clave, ca-ES) cae al recurso neutro si falta la clave catalana. Aquí se lee
    // solo el conjunto ca-ES (tryParents: false), y cada clave nueva o cambiada ha de estar en él, con su texto catalán y
    // distinto del castellano.
    [Fact]
    public void Cada_texto_del_contacto_tiene_su_traduccion_catalana_propia()
    {
        var recursos = new System.Resources.ResourceManager(typeof(TextosContratosAcceso));
        var catalan = recursos.GetResourceSet(System.Globalization.CultureInfo.GetCultureInfo("ca-ES"), createIfNotExists: true, tryParents: false);
        var neutro = recursos.GetResourceSet(System.Globalization.CultureInfo.InvariantCulture, createIfNotExists: true, tryParents: false);
        catalan.Should().NotBeNull("el ensamblado satélite ca-ES existe");
        neutro.Should().NotBeNull();

        var esperados = new Dictionary<string, string>
        {
            ["AltaContactoTitulo"] = "Contacte de l'Empresa contractista",
            ["AltaContactoNombre"] = "Persona de contacte d'aquest contracte",
            ["AltaContactoCorreo"] = "Correu del contacte",
            ["AltaContactoAyuda"] = "És el correu per convidar a pujar els documents. L’alta del contracte no envia cap invitació.",
        };
        foreach (var (clave, texto) in esperados)
        {
            catalan!.GetString(clave).Should().Be(texto, $"{clave} está traducida en el recurso ca-ES, sin caer al neutro");
            catalan.GetString(clave).Should().NotBe(neutro!.GetString(clave), $"{clave} en catalán no es el texto castellano");
        }
    }

    [Fact]
    public async Task Sin_Empresas_contratistas_el_paso_1_lo_dice_y_deja_dar_de_alta_la_primera()
    {
        var cut = await AbrirAltaAsync(new MediadorDePrueba { EmpresasContratistas = [] });

        cut.FindAll("select").Should().BeEmpty("no hay nada que elegir");
        cut.Markup.Should().Contain("No hay Empresas contratistas para elegir");
        cut.Find("[data-pieza=alta-empresa-contratista]").Should().NotBeNull();
    }

    [Fact]
    public async Task Dar_de_alta_una_Empresa_contratista_la_deja_elegida_y_continua_al_paso_2()
    {
        var mediador = new MediadorDePrueba();
        var cut = await AbrirAltaAsync(mediador);

        await EscribirContactoAsync(cut, 0, "Ana Pérez");
        await EscribirContactoAsync(cut, 1, "ana@example.com");
        await cut.Find("[data-pieza=abrir-alta-empresa] button").ClickAsync(new MouseEventArgs());
        BotonAltaEmpresa(cut).HasAttribute("disabled").Should().BeTrue("CIF y razón social son obligatorios");
        await EscribirEnAltaEmpresaAsync(cut, 0, " B10380186 ");
        BotonAltaEmpresa(cut).HasAttribute("disabled").Should().BeTrue("falta la razón social");
        await EscribirEnAltaEmpresaAsync(cut, 1, "Andamios Aragón S.L.");
        BotonAltaEmpresa(cut).HasAttribute("disabled").Should().BeTrue("faltan la actividad y el servicio de prevención");
        await cut.CompletarActividadYPrevencionAsync();
        cut.WaitForAssertion(() => BotonAltaEmpresa(cut).HasAttribute("disabled").Should().BeFalse(), TimeSpan.FromSeconds(5));
        await BotonAltaEmpresa(cut).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Tipo de contrato"), TimeSpan.FromSeconds(5));
        mediador.Enviadas.OfType<DarDeAltaEmpresaContratistaCommand>().Should().ContainSingle()
            .Which.Should().Be(new DarDeAltaEmpresaContratistaCommand("B10380186", "Andamios Aragón S.L.", "43.21", "No tiene SPA"));

        await BotonPie(cut, "Volver al paso anterior").ClickAsync(new MouseEventArgs());
        cut.Find(".drawer-superposicion .csa-disparador").TextContent.Trim().Should().Be("Andamios Aragón S.L.");
        (await EmpresasDelAltaAsync(cut)).Should().Equal("Andamios Aragón S.L. B10380186", "Montajes Moncayo S.L. B12345674");
        cut.FindAll("[data-pieza=alta-empresa-contratista]").Should().BeEmpty("tras el alta el formulario se cierra");
    }

    [Fact]
    public async Task Si_el_alta_de_la_Empresa_contratista_falla_el_error_va_al_campo_y_no_se_continua()
    {
        var mediador = new MediadorDePrueba
        {
            RespuestaAltaEmpresa = Result.Fallo<EmpresaContratistaDadaDeAlta>(
                Error.Crear("Empresa.CifDeBaja", "Ya existe una empresa dada de baja con este CIF.")),
        };
        var cut = await AbrirAltaAsync(mediador);

        await EscribirEnAltaEmpresaAsync(cut, 0, "B10380186");
        await EscribirEnAltaEmpresaAsync(cut, 1, "Andamios Aragón S.L.");
        await cut.CompletarActividadYPrevencionAsync();
        cut.WaitForAssertion(() => BotonAltaEmpresa(cut).HasAttribute("disabled").Should().BeFalse(), TimeSpan.FromSeconds(5));
        await BotonAltaEmpresa(cut).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Ya existe una empresa dada de baja con este CIF."), TimeSpan.FromSeconds(5));
        cut.Markup.Should().NotContain("Tipo de contrato", "sin Empresa contratista no se pasa al paso 2");
        cut.Find(".drawer-superposicion .csa-disparador").TextContent.Trim().Should().Be("Elige una Empresa contratista", "no se elige ninguna");
    }

    // --- Cotejo de CIF en el alta de la Empresa contratista (B-07c) ---

    private const string CifQueYaUsaTalveg = "B10380186";

    private static MediadorDePrueba ConCoincidencia() => new()
    {
        RespuestaCotejo = cif => Result.Exito(cif == CifQueYaUsaTalveg
            ? new CotejoCifEmpresaContratistaDto(new CoincidenciaCifDto("Andamios Aragón S.L.", CifQueYaUsaTalveg))
            : CotejoCifEmpresaContratistaDto.SinCoincidencia),
    };

    private static string? ValorDeAltaEmpresa(IRenderedComponent<ContratosAccesoLista> cut, int indice) =>
        cut.FindAll("[data-pieza=alta-empresa-contratista] input")[indice].GetAttribute("value");

    [Fact]
    public async Task Un_CIF_que_ya_usa_TALVEG_lo_dice_rellena_la_razon_social_y_el_alta_sigue_siendo_el_mismo_Command()
    {
        var mediador = ConCoincidencia();
        var cut = await AbrirAltaAsync(mediador);

        await EscribirContactoAsync(cut, 0, "Ana Pérez");
        await EscribirContactoAsync(cut, 1, "ana@example.com");
        await EscribirEnAltaEmpresaAsync(cut, 0, " b-10380186 ");

        cut.WaitForAssertion(() => cut.Find("[data-pieza=alta-empresa-ya-usa-talveg]").TextContent
            .Should().Contain("Andamios Aragón S.L. ya usa TALVEG").And.Contain("Hemos rellenado su razón social."), TimeSpan.FromSeconds(5));
        ValorDeAltaEmpresa(cut, 1).Should().Be("Andamios Aragón S.L.");
        cut.Find("[data-pieza=alta-empresa-rellenado]").TextContent.Trim().Should().Be("Rellenado automáticamente");
        mediador.Enviadas.OfType<CotejarCifEmpresaContratistaQuery>().Should().ContainSingle()
            .Which.Cif.Should().Be(CifQueYaUsaTalveg, "se coteja el CIF normalizado");

        await cut.CompletarActividadYPrevencionAsync();
        await BotonAltaEmpresa(cut).ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Tipo de contrato"), TimeSpan.FromSeconds(5));
        var alta = mediador.Enviadas.OfType<DarDeAltaEmpresaContratistaCommand>().Should().ContainSingle().Which;
        alta.RazonSocial.Should().Be("Andamios Aragón S.L.", "el cotejo no vincula nada: el alta es la de siempre");
        alta.Cif.Should().Be(CifQueYaUsaTalveg, "el alta lleva el CIF normalizado, como el cotejo");
    }

    [Fact]
    public async Task El_cotejo_solo_sale_con_un_CIF_completo_y_valido_y_una_vez_por_CIF()
    {
        var mediador = ConCoincidencia();
        var cut = await AbrirAltaAsync(mediador);

        await EscribirEnAltaEmpresaAsync(cut, 0, "B1038018");
        await EscribirEnAltaEmpresaAsync(cut, 0, "B10380187");
        mediador.Enviadas.OfType<CotejarCifEmpresaContratistaQuery>().Should().BeEmpty("incompleto o con el dígito de control mal no se coteja");

        await EscribirEnAltaEmpresaAsync(cut, 0, CifQueYaUsaTalveg);
        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=alta-empresa-ya-usa-talveg]").Should().ContainSingle(), TimeSpan.FromSeconds(5));
        await EscribirEnAltaEmpresaAsync(cut, 0, "B1038018");
        cut.FindAll("[data-pieza=alta-empresa-ya-usa-talveg]").Should().BeEmpty("el aviso era del CIF anterior");
        ValorDeAltaEmpresa(cut, 1).Should().BeNullOrEmpty("la razón social rellenada era del CIF anterior");
        await EscribirEnAltaEmpresaAsync(cut, 0, CifQueYaUsaTalveg);
        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=alta-empresa-ya-usa-talveg]").Should().ContainSingle(), TimeSpan.FromSeconds(5));

        mediador.Enviadas.OfType<CotejarCifEmpresaContratistaQuery>().Should().ContainSingle(
            "cada cotejo cuenta para los límites: el mismo CIF no se pregunta dos veces");
    }

    [Fact]
    public async Task Sin_coincidencia_el_formulario_no_dice_nada_del_CIF()
    {
        var mediador = ConCoincidencia();
        var cut = await AbrirAltaAsync(mediador);

        await EscribirEnAltaEmpresaAsync(cut, 0, "B12345674");

        cut.WaitForAssertion(() => mediador.Enviadas.OfType<CotejarCifEmpresaContratistaQuery>().Should().ContainSingle(), TimeSpan.FromSeconds(5));
        cut.FindAll("[data-pieza=alta-empresa-ya-usa-talveg]").Should().BeEmpty();
        cut.FindAll("[data-pieza=alta-empresa-cotejo-no-disponible]").Should().BeEmpty(
            "«sin coincidencia» no distingue «no existe» de «no se revela»: no se afirma ninguna de las dos");
        cut.FindAll("[data-pieza=alta-empresa-rellenado]").Should().BeEmpty();
        ValorDeAltaEmpresa(cut, 1).Should().BeNullOrEmpty();
    }

    [Theory]
    [InlineData("CotejoCif.LimiteSuperado")]
    [InlineData("AutorizacionInbound.SinCapacidad")]
    // El bloqueo de escritura del gate comercial (B-07b): el cotejo no dice que la cuenta está bloqueada; lo dice el alta, que
    // pasa por el mismo gate y enseña su mensaje.
    [InlineData("Tenant.Suspendido")]
    public async Task Un_cotejo_rechazado_avisa_sin_decir_por_que_y_no_impide_el_alta(string codigo)
    {
        var mediador = new MediadorDePrueba
        {
            RespuestaCotejo = _ => Result.Fallo<CotejoCifEmpresaContratistaDto>(Error.Crear(codigo, "Texto interno del rechazo.")),
        };
        var cut = await AbrirAltaAsync(mediador);
        await EscribirContactoAsync(cut, 0, "Ana Pérez");
        await EscribirContactoAsync(cut, 1, "ana@example.com");

        await EscribirEnAltaEmpresaAsync(cut, 0, CifQueYaUsaTalveg);

        cut.WaitForAssertion(() => cut.Find("[data-pieza=alta-empresa-cotejo-no-disponible]").TextContent
            .Should().Be("No hemos podido comprobar si esta Empresa ya usa TALVEG. Escribe su razón social para seguir."), TimeSpan.FromSeconds(5));
        cut.Markup.Should().NotContain("Texto interno del rechazo.");

        await EscribirEnAltaEmpresaAsync(cut, 1, "Andamios Aragón S.L.");
        await cut.CompletarActividadYPrevencionAsync();
        cut.WaitForAssertion(() => BotonAltaEmpresa(cut).HasAttribute("disabled").Should().BeFalse(), TimeSpan.FromSeconds(5));
        await BotonAltaEmpresa(cut).ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Tipo de contrato"), TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Si_el_cotejo_lanza_el_formulario_avisa_y_sigue()
    {
        var mediador = new MediadorDePrueba { RespuestaCotejo = _ => throw new InvalidOperationException("fallo de base de datos") };
        var cut = await AbrirAltaAsync(mediador);

        await EscribirEnAltaEmpresaAsync(cut, 0, CifQueYaUsaTalveg);

        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=alta-empresa-cotejo-no-disponible]").Should().ContainSingle(), TimeSpan.FromSeconds(5));
        cut.Markup.Should().NotContain("fallo de base de datos");
    }

    // WaitForAssertion de bUnit solo reevalúa en cada repintado. Con el cotejo en vuelo (el mediador espera) no hay otro
    // repintado tras enviarse la Query, porque el que provoca el EventCallback ocurre antes del Send.Yield: la aserción
    // se queda en «vacío» hasta el tiempo límite. Aquí se sondea la lista del mediador, que no depende del DOM.
    private static void EsperarCotejosEnviados(MediadorDePrueba mediador, int cantidad) =>
        SpinWait.SpinUntil(() => mediador.Enviadas.OfType<CotejarCifEmpresaContratistaQuery>().Count() >= cantidad, TimeSpan.FromSeconds(5))
            .Should().BeTrue($"se esperaban {cantidad} cotejo(s) enviado(s)");

    [Fact]
    public async Task El_cotejo_no_pisa_una_razon_social_ya_escrita()
    {
        var mediador = ConCoincidencia();
        var cut = await AbrirAltaAsync(mediador);

        await EscribirEnAltaEmpresaAsync(cut, 1, "Andamios del Ebro");
        await EscribirEnAltaEmpresaAsync(cut, 0, CifQueYaUsaTalveg);

        cut.WaitForAssertion(() => cut.Find("[data-pieza=alta-empresa-ya-usa-talveg]").TextContent
            .Should().Contain("Andamios Aragón S.L. ya usa TALVEG").And.NotContain("Hemos rellenado"), TimeSpan.FromSeconds(5));
        cut.FindAll("[data-pieza=alta-empresa-rellenado]").Should().BeEmpty();
        // El atributo value del input solo lo escribe Blazor al repintar un valor ajeno a lo tecleado (ver CampoTexto): lo escrito a mano
        // no aparece en él. Lo que prueba que el cotejo no lo pisó es la razón social que viaja en el alta.
        await cut.CompletarActividadYPrevencionAsync();
        await BotonAltaEmpresa(cut).ClickAsync(new MouseEventArgs());
        mediador.Enviadas.OfType<DarDeAltaEmpresaContratistaCommand>().Should().ContainSingle()
            .Which.RazonSocial.Should().Be("Andamios del Ebro", "el cotejo no pisa lo que ya estaba escrito");
    }

    [Fact]
    public async Task La_respuesta_de_un_cotejo_en_vuelo_no_se_aplica_si_el_CIF_ya_es_otro()
    {
        var espera = new TaskCompletionSource();
        var mediador = new MediadorDePrueba
        {
            RespuestaCotejo = ConCoincidencia().RespuestaCotejo,
            EsperaCotejo = (CifQueYaUsaTalveg, espera),
        };
        var cut = await AbrirAltaAsync(mediador);

        var enVuelo = EscribirEnAltaEmpresaAsync(cut, 0, CifQueYaUsaTalveg);
        EsperarCotejosEnviados(mediador, 1);
        await EscribirEnAltaEmpresaAsync(cut, 0, "B12345674");
        espera.SetResult();
        await enVuelo;

        cut.WaitForAssertion(() => mediador.Enviadas.OfType<CotejarCifEmpresaContratistaQuery>().Should().HaveCount(2), TimeSpan.FromSeconds(5));
        cut.FindAll("[data-pieza=alta-empresa-ya-usa-talveg]").Should().BeEmpty("la coincidencia era del CIF anterior");
        ValorDeAltaEmpresa(cut, 1).Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task Descartar_lo_escrito_con_un_cotejo_en_vuelo_no_rellena_el_formulario_vacio_y_olvida_lo_cotejado()
    {
        var espera = new TaskCompletionSource();
        var mediador = new MediadorDePrueba
        {
            RespuestaCotejo = ConCoincidencia().RespuestaCotejo,
            EsperaCotejo = (CifQueYaUsaTalveg, espera),
        };
        var cut = await AbrirAltaAsync(mediador);
        await ElegirEmpresaDelAltaAsync(cut, EmpresaId);

        var enVuelo = EscribirEnAltaEmpresaAsync(cut, 0, CifQueYaUsaTalveg);
        EsperarCotejosEnviados(mediador, 1);
        await BotonPie(cut, "Continuar al contrato").ClickAsync(new MouseEventArgs());
        await cut.FindAll("[data-pieza=alta-empresa-contratista] button").First(b => b.TextContent.Trim() == "Descartar lo escrito")
            .ClickAsync(new MouseEventArgs());
        espera.SetResult();
        await enVuelo;

        cut.FindAll("[data-pieza=alta-empresa-ya-usa-talveg]").Should().BeEmpty("la respuesta era de un formulario ya descartado");
        cut.FindAll("[data-pieza=alta-empresa-contratista] input").Should().OnlyContain(i => string.IsNullOrEmpty(i.GetAttribute("value")));

        await EscribirEnAltaEmpresaAsync(cut, 0, CifQueYaUsaTalveg);
        cut.WaitForAssertion(() => cut.FindAll("[data-pieza=alta-empresa-ya-usa-talveg]").Should().ContainSingle(), TimeSpan.FromSeconds(5));
        mediador.Enviadas.OfType<CotejarCifEmpresaContratistaQuery>().Should().HaveCount(2, "descartar olvida lo cotejado: se vuelve a preguntar");
    }

    [Fact]
    public void Los_textos_del_cotejo_no_llevan_jerga_interna_en_es_ni_en_ca()
    {
        string[] claves =
        [
            "AltaEmpresaCifAyuda", "AltaEmpresaYaUsaTalveg", "AltaEmpresaRazonSocialRellenada",
            "AltaEmpresaRellenadoAutomaticamente", "AltaEmpresaCotejoNoDisponible",
        ];
        var recursos = new System.Resources.ResourceManager(typeof(TextosContratosAcceso));
        foreach (var cultura in new[] { "es-ES", "ca-ES" })
        {
            foreach (var clave in claves)
            {
                var texto = recursos.GetString(clave, System.Globalization.CultureInfo.GetCultureInfo(cultura));
                texto.Should().NotBeNullOrWhiteSpace($"{clave} existe en {cultura}");
                texto.Should().NotContainAny("Tenant", "TCE", "TEC", "Inbound", "Outbound");
            }
        }

        recursos.GetString("AltaEmpresaYaUsaTalveg", System.Globalization.CultureInfo.GetCultureInfo("ca-ES"))
            .Should().Be("{0} ja fa servir TALVEG", "el catalán no cae al texto en español");
    }

    private static AngleSharp.Dom.IElement BotonPie(IRenderedComponent<ContratosAccesoLista> cut, string texto) =>
        cut.FindAll(".drawer-pie button").FirstOrDefault(b => b.TextContent.Trim() == texto)
            ?? cut.FindAll("button").First(b => b.TextContent.Trim() == texto);

    private static async Task EscribirEmpresaNuevaAsync(IRenderedComponent<ContratosAccesoLista> cut)
    {
        await EscribirEnAltaEmpresaAsync(cut, 0, "B10380186");
        await EscribirEnAltaEmpresaAsync(cut, 1, "Andamios Aragón S.L.");
        await cut.CompletarActividadYPrevencionAsync();
        cut.WaitForAssertion(() => BotonAltaEmpresa(cut).HasAttribute("disabled").Should().BeFalse(), TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Un_error_del_alta_de_la_Empresa_contratista_que_no_es_de_un_campo_sale_como_mensaje_del_formulario()
    {
        var mediador = new MediadorDePrueba
        {
            RespuestaAltaEmpresa = Result.Fallo<EmpresaContratistaDadaDeAlta>(
                Error.Crear("Inbound.SinCapacidad", "No puedes gestionar contratos de acceso.")),
        };
        var cut = await AbrirAltaAsync(mediador);

        await EscribirEmpresaNuevaAsync(cut);
        await BotonAltaEmpresa(cut).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Find("[data-pieza=alta-empresa-error]").TextContent.Should().Be("No puedes gestionar contratos de acceso."),
            TimeSpan.FromSeconds(5));
        cut.FindAll("[data-pieza=alta-empresa-contratista] .campo-mensaje-error").Should().ContainSingle(
            "el error sin campo no se pega a la identificación fiscal ni a la razón social");
        cut.Markup.Should().NotContain("Tipo de contrato");
    }

    [Fact]
    public async Task Salir_del_paso_1_con_una_Empresa_contratista_escrita_sin_dar_de_alta_avisa_y_no_cambia_de_paso()
    {
        var cut = await AbrirAltaAsync();
        await ElegirEmpresaDelAltaAsync(cut, EmpresaId);
        await EscribirContactoAsync(cut, 0, "Ana Pérez");
        await EscribirContactoAsync(cut, 1, "ana@example.com");
        await EscribirEmpresaNuevaAsync(cut);

        await BotonPie(cut, "Continuar al contrato").ClickAsync(new MouseEventArgs());

        cut.Find("[data-pieza=alta-empresa-sin-terminar]").TextContent.Should().Contain("sin dar de alta");
        cut.Markup.Should().NotContain("Tipo de contrato", "lo escrito se perdería al dejar el paso 1");

        await cut.FindAll("[data-pieza=alta-empresa-contratista] button").First(b => b.TextContent.Trim() == "Descartar lo escrito").ClickAsync(new MouseEventArgs());
        cut.FindAll("[data-pieza=alta-empresa-sin-terminar]").Should().BeEmpty();
        cut.FindAll("[data-pieza=alta-empresa-contratista] input").Should().OnlyContain(i => string.IsNullOrEmpty(i.GetAttribute("value")),
            "descartar vacía el formulario");

        await BotonPie(cut, "Continuar al contrato").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Tipo de contrato"), TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Salir_del_paso_1_sin_nada_escrito_en_el_alta_de_Empresa_contratista_no_avisa()
    {
        var cut = await AbrirAltaAsync();
        await ElegirEmpresaDelAltaAsync(cut, EmpresaId);
        await EscribirContactoAsync(cut, 0, "Ana Pérez");
        await EscribirContactoAsync(cut, 1, "ana@example.com");

        await BotonPie(cut, "Continuar al contrato").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Tipo de contrato"), TimeSpan.FromSeconds(5));
        cut.FindAll("[data-pieza=alta-empresa-sin-terminar]").Should().BeEmpty();
    }

    [Fact]
    public async Task Mientras_se_da_de_alta_la_Empresa_contratista_el_pie_del_cajon_queda_desactivado()
    {
        var espera = new TaskCompletionSource();
        var cut = await AbrirAltaAsync(new MediadorDePrueba { EsperaAltaEmpresa = espera });
        await ElegirEmpresaDelAltaAsync(cut, EmpresaId);
        await EscribirContactoAsync(cut, 0, "Ana Pérez");
        await EscribirContactoAsync(cut, 1, "ana@example.com");
        await EscribirEmpresaNuevaAsync(cut);

        // Sin esperar: el alta queda en curso hasta espera.SetResult(), y ClickAsync no volvería antes.
        var pulsacion = BotonAltaEmpresa(cut).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() =>
        {
            BotonPie(cut, "Continuar al contrato").HasAttribute("disabled").Should().BeTrue("con una Empresa ya elegida, solo el alta en curso lo desactiva");
            BotonPie(cut, "Continuar al contrato").GetAttribute("title").Should().Be(MotivoAltaEmpresaEnCurso);
        }, TimeSpan.FromSeconds(5));

        espera.SetResult();
        await pulsacion;

        // La Empresa contratista dada de alta sustituye a la elegida y vacía su contacto: no continúa solo, pero el pie vuelve.
        cut.WaitForAssertion(() => BotonPie(cut, "Continuar al contrato").HasAttribute("disabled").Should().BeFalse(), TimeSpan.FromSeconds(5));
        cut.Markup.Should().NotContain(MotivoAltaEmpresaEnCurso);
    }

    private const string MotivoAltaEmpresaEnCurso = "Espera a que termine el alta de la Empresa contratista.";

    // ------------------------------------------------------------ Nivel máximo de subcontrata (DECISION_LOG 3585)

    // El selector de nivel es el único cuya primera opción es «Sin fijar» y cuyas demás son números.
    private static AngleSharp.Dom.IElement SelectorNivel<T>(IRenderedComponent<T> cut) where T : IComponent =>
        cut.FindAll("select").Single(s => s.QuerySelectorAll("option").Skip(1).Any()
            && s.QuerySelectorAll("option").Skip(1).All(o => int.TryParse(o.TextContent.Trim(), out _)));

    [Fact]
    public async Task El_alta_ofrece_niveles_de_0_a_5_y_propone_el_3()
    {
        var cut = await AbrirAltaAsync();
        await ElegirEmpresaDelAltaAsync(cut, EmpresaId);
        await EscribirContactoAsync(cut, 0, "Ana Pérez");
        await EscribirContactoAsync(cut, 1, "ana@example.com");
        await BotonPie(cut, "Continuar al contrato").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Tipo de contrato"), TimeSpan.FromSeconds(5));

        await cut.InvokeAsync(() => cut.FindComponents<SeccionPlegable>().Single(s => s.Instance.Titulo.StartsWith("Límites", StringComparison.Ordinal))
            .Instance.AbiertaChanged.InvokeAsync(true));
        var selector = SelectorNivel(cut);
        selector.QuerySelectorAll("option").Select(o => o.TextContent.Trim())
            .Should().Equal("Sin fijar", "0", "1", "2", "3", "4", "5");
        selector.GetAttribute("value").Should().Be("3", "el alta propone el nivel por defecto");
    }

    [Theory]
    [InlineData("4", 4)]
    [InlineData("5", 5)]
    public async Task Editar_las_condiciones_guarda_un_nivel_de_4_o_5(string opcion, int esperado)
    {
        var mediador = Preparar();
        var cut = Render<EditarCondicionesContratoDrawer>(p => p
            .Add(d => d.Contrato, Contrato())
            .Add(d => d.Visible, true));

        var selector = SelectorNivel(cut);
        selector.QuerySelectorAll("option").Select(o => o.TextContent.Trim())
            .Should().Equal("Sin fijar", "0", "1", "2", "3", "4", "5");
        selector.GetAttribute("value").Should().Be("1", "la edición parte del nivel que el contrato ya tiene, no del propuesto");

        await selector.ChangeAsync(new ChangeEventArgs { Value = opcion });
        await cut.FindAll("button").First(b => b.TextContent.Trim() == "Guardar").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => mediador.Enviadas.OfType<FijarCondicionesContratoAccesoCommand>().Should().ContainSingle()
            .Which.Condiciones.NivelMaxSubcontrata.Should().Be(esperado), TimeSpan.FromSeconds(5));
    }

    // Hallazgo 7: el comando sustituye todas las condiciones. El reintento debe incluir los cambios de la otra Gestora CAE.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Tras_un_conflicto_de_version_el_cajon_recarga_las_condiciones_vigentes_antes_de_volver_a_guardar(bool recargaDisponible)
    {
        var versionNueva = Guid.Parse("eeeeeeee-0000-0000-0000-000000000002");
        var contratoInicial = Contrato(fin: new DateOnly(2099, 12, 31));
        var contratoVigente = contratoInicial with
        {
            Version = versionNueva,
            Tipo = TipoContratoAcceso.Obra,
            CupoTrabajadores = 25,
        };
        var conflicto = Error.Crear(ConcurrenciaOptimista.CodigoConflicto, "Otra persona ha cambiado el contrato.");
        var relectura = new TaskCompletionSource<ContratoAccesoDto?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lectura = Task.FromResult<ContratoAccesoDto?>(contratoInicial);
        var mediador = Preparar(new MediadorDePrueba
        {
            LeerContratoAsync = id => id == ContratoId ? lectura : Task.FromResult<ContratoAccesoDto?>(null),
            RespuestaCondiciones = c =>
            {
                if (c.Version == versionNueva)
                    return Result.Exito();
                lectura = relectura.Task;
                return Result.Fallo(conflicto);
            },
        });
        var cut = Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));
        var plazo = TimeSpan.FromSeconds(5);
        AngleSharp.Dom.IElement Boton(string texto) => cut.FindAll("button").First(b => b.TextContent.Trim() == texto);
        AngleSharp.Dom.IElement Guardar() => cut.Find(".drawer-pie button.boton-primario");

        await Boton("Editar").ClickAsync(new MouseEventArgs());
        await SelectorNivel(cut).ChangeAsync(new ChangeEventArgs { Value = "4" });
        var guardado = Guardar().ClickAsync(new MouseEventArgs());
        try
        {
            await cut.WaitForAssertionAsync(() =>
            {
                mediador.Enviadas.OfType<ObtenerContratoAccesoPorIdQuery>().Should().HaveCount(2);
                Guardar().HasAttribute("disabled").Should().BeTrue("la relectura sigue pendiente");
            }, plazo);
        }
        finally
        {
            // Una relectura que falla lanza; null significa que el contrato ya no se ve y tiene su propia prueba.
            if (recargaDisponible)
                relectura.SetResult(contratoVigente);
            else
                relectura.SetException(new InvalidOperationException("La relectura ha fallado."));
            await guardado;
        }

        var primerEnvio = mediador.Enviadas.OfType<FijarCondicionesContratoAccesoCommand>().Should().ContainSingle().Which;
        primerEnvio.Version.Should().Be(VersionContrato);
        primerEnvio.Condiciones.NivelMaxSubcontrata.Should().Be(4);

        if (!recargaDisponible)
        {
            Guardar().HasAttribute("disabled").Should().BeTrue("la relectura del contrato vigente falló");
            Guardar().GetAttribute("title").Should().Be(conflicto.Mensaje);
            await Boton("Cancelar").ClickAsync(new MouseEventArgs());
            await Boton("Descartar cambios").ClickAsync(new MouseEventArgs());
            lectura = Task.FromResult<ContratoAccesoDto?>(contratoVigente);
            await Boton("Editar").ClickAsync(new MouseEventArgs());
        }

        await cut.WaitForAssertionAsync(() =>
        {
            cut.Markup.Should().Contain(conflicto.Mensaje);
            SelectorNivel(cut).GetAttribute("value").Should().Be("1", "el campo vuelve al nivel vigente tras la recarga");
            Guardar().HasAttribute("disabled").Should().BeFalse();
        }, plazo);

        await SelectorNivel(cut).ChangeAsync(new ChangeEventArgs { Value = "3" });
        await Guardar().ClickAsync(new MouseEventArgs());

        var envios = mediador.Enviadas.OfType<FijarCondicionesContratoAccesoCommand>().ToArray();
        envios.Should().HaveCount(2);
        var reintento = envios[1];
        reintento.Version.Should().Be(versionNueva);
        reintento.Condiciones.Tipo.Should().Be(TipoContratoAcceso.Obra, "el tipo que fijó la otra Gestora CAE no se pisa");
        reintento.Condiciones.CupoTrabajadores.Should().Be(25, "el cupo que fijó la otra Gestora CAE no se pisa");
        reintento.Condiciones.NivelMaxSubcontrata.Should().Be(3);
    }

    [Fact]
    public async Task Si_al_recargar_tras_un_conflicto_el_contrato_ya_no_se_ve_el_cajon_se_cierra_y_la_ficha_lo_dice()
    {
        ContratoAccesoDto? vigente = Contrato(fin: new DateOnly(2099, 12, 31));
        Preparar(new MediadorDePrueba
        {
            LeerContratoAsync = id => Task.FromResult(id == ContratoId ? vigente : null),
            RespuestaCondiciones = _ =>
            {
                vigente = null;
                return Result.Fallo(Error.Crear(ConcurrenciaOptimista.CodigoConflicto, "Otra persona ha cambiado el contrato."));
            },
        });
        var cut = Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));
        await cut.FindAll("button").First(b => b.TextContent.Trim() == "Editar").ClickAsync(new MouseEventArgs());
        await SelectorNivel(cut).ChangeAsync(new ChangeEventArgs { Value = "4" });

        await cut.Find(".drawer-pie button.boton-primario").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.FindComponents<FichaNoEncontrada>().Should().ContainSingle());
        cut.FindAll(".drawer-pie button.boton-primario").Should().BeEmpty();
        cut.FindAll("button").Select(b => b.TextContent.Trim()).Should().NotContain("Editar");
    }

    /// <summary>La lectura que ya no lo devuelve basta: no hace falta otra, que podría fallar y dejar a la vista el Centro anterior.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_una_sola_lectura_que_ya_no_ve_el_contrato_la_ficha_lo_dice_sin_nombres_anteriores(bool vinculando)
    {
        var noVisible = false;
        var lecturasSinContrato = 0;
        ContratoAccesoDto contrato = vinculando ? SinVincular() : Contrato(fin: new DateOnly(2099, 12, 31));
        Preparar(new MediadorDePrueba
        {
            LeerContratoAsync = _ => !noVisible ? Task.FromResult<ContratoAccesoDto?>(contrato)
                : ++lecturasSinContrato == 1 ? Task.FromResult<ContratoAccesoDto?>(null)
                : throw new InvalidOperationException("La segunda lectura falla."),
            RespuestaCondiciones = _ => Result.Fallo(Error.Crear(ConcurrenciaOptimista.CodigoConflicto, "Otra persona ha cambiado el contrato.")),
            RespuestaVinculo = Result.Fallo(Error.Crear("X.Conflicto", "otra version")),
        });
        var cut = Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));
        cut.Markup.Should().Contain("Planta Zaragoza Norte", "control: el nombre del Centro estaba a la vista");

        if (vinculando)
        {
            await AbrirVincularAsync(cut);
            noVisible = true;
            await PrincipalDelDialogo(cut).ClickAsync(new MouseEventArgs());
        }
        else
        {
            await cut.FindAll("button").First(b => b.TextContent.Trim() == "Editar").ClickAsync(new MouseEventArgs());
            await SelectorNivel(cut).ChangeAsync(new ChangeEventArgs { Value = "4" });
            noVisible = true;
            await cut.Find(".drawer-pie button.boton-primario").ClickAsync(new MouseEventArgs());
        }

        cut.WaitForAssertion(() => cut.FindComponents<FichaNoEncontrada>().Should().ContainSingle());
        cut.Markup.Should().NotContain("Planta Zaragoza Norte");
        lecturasSinContrato.Should().Be(1);
    }

    // ------------------------------------------------------------ Menú

    private static ContextoMenuLateral ContextoMenu(bool lineaInbound, string rol = Roles.Administrador) => new(
        new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, rol)], "prueba")),
        null, true, false, PerfilVocabularioTenant.Consultora, false, LineaInboundVigente: lineaInbound);

    [Fact]
    public void La_seccion_Inbound_del_menu_solo_aparece_con_la_linea_Inbound_vigente()
    {
        CatalogoMenuLateral.Visibles(ContextoMenu(lineaInbound: false)).Select(g => g.Grupo.Id).Should().NotContain("inbound");

        var grupos = CatalogoMenuLateral.Visibles(ContextoMenu(lineaInbound: true));

        var inbound = grupos.Single(g => g.Grupo.Id == "inbound");
        inbound.Enlaces.Select(e => e.Ruta).Should().BeEquivalentTo("inbound/validacion", "inbound/plantillas", "inbound/bitacora", "inbound/informacion-centro");
    }

    // El gate de la línea Inbound (LineaInboundVigenteDelProductoContratado y AdmisionDeDestinos) lo cubre
    // LineaInboundVigenteGateTests.
}
