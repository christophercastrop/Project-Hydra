using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Clientes.Queries.ObtenerClientesParaSelector;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Empresas.Commands.CrearEmpresa;
using CaeManager.Application.Empresas.Commands.EliminarEmpresa;
using CaeManager.Application.Empresas.Commands.EliminarEmpresas;
using CaeManager.Application.Empresas.Commands.RestaurarEmpresa;
using CaeManager.Application.Clientes.Commands.EliminarClientes;
using CaeManager.Application.Empresas.Queries.ObtenerClientesDeEmpresa;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresaPorId;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresas;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Application.Tenants.Queries.ObtenerPerfilVocabularioActual;
using CaeManager.Application.Tenants.Queries.UsaRotulosPrimeraPersona;
using CaeManager.Application.Usuarios.Queries.ObtenerPersonasConCartera;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Tenants;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Empresas.Pages;
using FluentAssertions;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Doble = CaeManager.Web.Tests.LecturasTrasUnCambioDeOtroCircuitoTests.Doble;

namespace CaeManager.Web.Tests;

/// <summary>
/// Lista de Empresas contra su mockup Gen 2 («Empresas TALVEG.dc.html»). El
/// vacío por filtro, los chips y la rejilla de cabecera, que ya existían y se
/// conservan, los sigue probando <see cref="EmpresasVacioPorFiltroTests"/>; la
/// casilla de «los de esta página», <see cref="SeleccionarTodosDiceQueEsLaPaginaTests"/>.
///
/// <para>
/// La fila desplegada son los documentos de la Empresa que piden trabajo, cada uno con la
/// única acción «Gestionar» (decisión de Chris, 2026-10-18; sustituye a los Clientes
/// empresariales de la decisión de 2026-10-08). Los Clientes de la Empresa solo salen en el
/// filtro y la agrupación «Por Cliente», acotados a su cartera de gestión.
/// La entidad Empresa no lleva ningún rol CAE: nada de esto es un «tipo».
/// </para>
///
/// <para>
/// El doble del mediador guarda las empresas y APLICA lo que recibe, igual que
/// <c>ObtenerEmpresasQueryHandler</c>: búsqueda solo por razón social, estado
/// documental con <see cref="EstadoDocumentalFiltro.Coincide"/> y paginación
/// con <c>Pagina</c>/<c>TamanoPagina</c>. Un doble que ignorase cualquiera de
/// ellos dejaría en verde una pantalla que no los envía.
/// </para>
/// </summary>
public partial class EmpresasListaGen2Tests : BunitContext
{
    /// <summary>La página monta AtajosListaTeclado, que importa un módulo JS.</summary>
    public EmpresasListaGen2Tests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        this.ConRolDeEscritura();
    }

    private sealed class MediatorFalso : IMediator
    {
        public List<EmpresaListaDto> Almacen { get; } = [];
        public int? EliminadosForzados { get; set; }
        /// <summary>Ids que el lote pide y no elimina: no entran en IdsEliminados.</summary>
        public HashSet<Guid> NoEliminables { get; } = [];
        public Dictionary<Guid, List<ClienteDeEmpresaDto>> ClientesDe { get; } = [];
        public HashSet<Guid> ClientesQueFallan { get; } = [];

        /// <summary>Los Clientes del alcance de lectura de quien mira (lo que devuelve el selector de Clientes): las opciones del filtro «Cliente».</summary>
        public List<ClienteSelectorDto> ClientesVisibles { get; } = [];

        /// <summary>Lo que devuelve la lectura del documento que abre el formulario de corrección de una incidencia.</summary>
        public CaeManager.Application.Documentos.Queries.ObtenerDocumentoPorId.DocumentoDetalleDto? Documento { get; set; }

        /// <summary>Lo que devuelve la consulta de la cabecera «Gestor CAE» a una cuenta del Operador CAE.</summary>
        public List<CarterasDeOperacion> Carteras { get; } = [];

        /// <summary>
        /// Lo que devuelve la otra consulta de la cabecera, la del Administrador del Tenant
        /// propietario. Con las dos vacías la cabecera no se pinta.
        /// </summary>
        public List<CarterasDeOperacion> CarterasComoPropietario { get; } = [];

        /// <summary>Los apoyos vivos de quien mira: lo que decide si la cabecera le ofrece «Desasignarme».</summary>
        public CaeManager.Application.Operaciones.ApoyoCartera.Queries.ApoyosDeCarteraDto Apoyos { get; set; } =
            CaeManager.Application.Operaciones.ApoyoCartera.Queries.ApoyosDeCarteraDto.Vacio;

        /// <summary>A quién se le puede proponer un apoyo desde «+ Dar acceso».</summary>
        public List<CaeManager.Application.Operaciones.ApoyoCartera.Queries.DestinatarioDeApoyoDto> DestinatariosDeApoyo { get; } = [];

        /// <summary>
        /// Empresas fuera del alcance de gestión: la consulta de la fila desplegada devuelve vacío aunque
        /// tengan Clientes empresariales, igual que <c>ObtenerClientesDeEmpresaQueryHandler</c> (REC-153). La
        /// guarda real la prueban ObtenerClientesDeEmpresaQueryTests (Application) y
        /// ClientesDeEmpresaBajoAlcanceDeGestionTests (Postgres); este doble solo la reproduce.
        /// </summary>
        public HashSet<Guid> FueraDeGestion { get; } = [];
        public PerfilVocabularioTenant Perfil { get; set; } = PerfilVocabularioTenant.Consultora;
        /// <summary>false = Operador CAE externo trabajando en un Tenant beneficiario ajeno.</summary>
        public bool EsDelPropioTenant { get; set; } = true;
        public ListaSegura<object> Enviadas { get; } = [];
        public List<CancellationToken> Tokens { get; } = [];

        /// <summary>
        /// Si devuelve una tarea para la petición, esa es la respuesta: permite
        /// retenerla con un <see cref="TaskCompletionSource{TResult}"/> y
        /// resolverla fuera de orden.
        /// </summary>
        public Func<object, Task<object>?>? Retener { get; set; }

        /// <summary>Por defecto, un usuario mono-Tenant: sin selector ni cabecera de empresa gestionada.</summary>
        public List<ClienteAutorizadoDto> Autorizados { get; } = [new(Guid.NewGuid(), "Propia", EsOrigen: true)];

        /// <summary>Si se fija, la respuesta de la lista de Tenants autorizados espera a esta tarea (mediador asíncrono).</summary>
        public Task? RetenerAutorizados { get; set; }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviadas.Add(request);
            Tokens.Add(cancellationToken);

            if (request is ObtenerClientesAutorizadosQuery && RetenerAutorizados is { } espera)
                await espera;

            if (Retener?.Invoke(request) is { } retenida)
                return (TResponse)await retenida;

            return (TResponse)Responder(request);
        }

        private object Responder(object request) => request switch
        {
            ObtenerPerfilVocabularioActualQuery => Perfil,
            ObtenerClientesAutorizadosQuery => Autorizados,
            UsaRotulosPrimeraPersonaQuery => Perfil == PerfilVocabularioTenant.ClienteDirecto && EsDelPropioTenant,
            ObtenerEmpresasQuery q => Filtrar(q),
            ObtenerClientesDeEmpresaQuery c => ClientesQueFallan.Contains(c.EmpresaId)
                ? throw new InvalidOperationException("Fallo simulado de la consulta de clientes de la empresa.")
                : (IReadOnlyList<ClienteDeEmpresaDto>)(FueraDeGestion.Contains(c.EmpresaId)
                    ? []
                    : (ClientesDe.GetValueOrDefault(c.EmpresaId) ?? []).ToList()),
            ObtenerClientesParaSelectorQuery => (IReadOnlyList<ClienteSelectorDto>)ClientesVisibles.ToList(),
            ObtenerPersonasConCarteraQuery => (IReadOnlyList<CarterasDeOperacion>)Carteras,
            CaeManager.Application.Usuarios.Queries.ObtenerOperadoresCaeDeMiTenant.ObtenerOperadoresCaeDeMiTenantQuery => (IReadOnlyList<CarterasDeOperacion>)CarterasComoPropietario,
            // Los botones de la cabecera «Gestor CAE» (PanelDarAcceso en su forma de cabecera): aquí, sin apoyos.
            CaeManager.Application.Operaciones.ApoyoCartera.Queries.ObtenerPropuestasApoyoPendientesQuery =>
                new CaeManager.Application.Operaciones.ApoyoCartera.Queries.PropuestasApoyoPendientesDto([], []),
            CaeManager.Application.Operaciones.ApoyoCartera.Queries.ObtenerApoyosDeCarteraQuery => Apoyos,
            CaeManager.Application.Operaciones.ApoyoCartera.Queries.ObtenerDestinatariosDeApoyoQuery =>
                (IReadOnlyList<CaeManager.Application.Operaciones.ApoyoCartera.Queries.DestinatarioDeApoyoDto>)DestinatariosDeApoyo,
            CaeManager.Application.Operaciones.ApoyoCartera.Commands.ProponerApoyoCarteraCommand => Result.Exito(Guid.NewGuid()),
            CaeManager.Application.Operaciones.ApoyoCartera.Commands.DesasignarmeDeApoyoCommand => Desasignar(),
            // El formulario de corrección de una incidencia (DrawerGestionDocumento).
            CaeManager.Application.Documentos.Queries.ObtenerDocumentoPorId.ObtenerDocumentoPorIdQuery => Documento!,
            CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadoresParaSelector.ObtenerTrabajadoresParaSelectorQuery =>
                (IReadOnlyList<CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadoresParaSelector.TrabajadorSelectorDto>)[],
            CaeManager.Application.Vehiculos.Queries.ObtenerVehiculosParaSelector.ObtenerVehiculosParaSelectorQuery =>
                (IReadOnlyList<CaeManager.Application.Vehiculos.Queries.ObtenerVehiculosParaSelector.VehiculoSelectorDto>)[],
            CaeManager.Application.Empresas.Queries.ObtenerEmpresasParaSelector.ObtenerEmpresasParaSelectorQuery =>
                (IReadOnlyList<CaeManager.Application.Empresas.Queries.ObtenerEmpresasParaSelector.EmpresaSelectorDto>)[],
            CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento.ObtenerTiposDocumentoQuery =>
                (IReadOnlyList<CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento.TipoDocumentoListaDto>)[],
            CaeManager.Application.Documentos.Commands.RenovarDocumento.RenovarDocumentoCommand renovar => Result.Exito(renovar.Id),
            CrearEmpresaCommand => Result.Exito(Guid.NewGuid()),
            EliminarEmpresaCommand => Result.Exito(),
            EliminarEmpresasCommand lote => Result.Exito(new ResultadoEliminacionLoteDto(
                EliminadosForzados ?? lote.Ids.Count(id => !NoEliminables.Contains(id)),
                lote.Ids.Where(NoEliminables.Contains).Select(_ => "No se pudo borrar.").ToList(),
                EliminadosForzados is null ? lote.Ids.Where(id => !NoEliminables.Contains(id)).ToList() : null)),
            RestaurarEmpresaCommand => Result.Exito(),
            _ => throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}.")
        };

        /// <summary>Como el handler cuando acepta: el apoyo deja de estar vivo y la lectura siguiente ya no lo trae.</summary>
        private Result Desasignar()
        {
            Apoyos = CaeManager.Application.Operaciones.ApoyoCartera.Queries.ApoyosDeCarteraDto.Vacio;
            return Result.Exito();
        }

        /// <summary>
        /// Los Clientes de la Empresa que cuentan para el filtro y la agrupación: los de su cartera de GESTIÓN
        /// (<see cref="FueraDeGestion"/> no tiene ninguno) que están en el alcance de lectura de quien mira
        /// (<see cref="ClientesVisibles"/>), como <c>ObtenerEmpresasQueryHandler.ClientesAlcanzadosAsync</c>.
        /// </summary>
        private IEnumerable<ClienteDeEmpresaDto> ClientesAlcanzados(Guid empresaId) =>
            FueraDeGestion.Contains(empresaId)
                ? []
                : (ClientesDe.GetValueOrDefault(empresaId) ?? []).Where(c => ClientesVisibles.Any(v => v.Id == c.Id));

        private string? ClientePrincipalDe(EmpresaListaDto empresa) =>
            ClientesAlcanzados(empresa.Id).Select(c => c.RazonSocial).OrderBy(n => n, StringComparer.Ordinal).FirstOrDefault();

        /// <summary>Mismo orden de pasos que el handler: filtra, ordena por razón social (o por Cliente) y desempata por Id, pagina.</summary>
        public ResultadoPaginado<EmpresaListaDto> Filtrar(ObtenerEmpresasQuery q)
        {
            var filtradas = Almacen
                .Where(e => q.EmpresaId is null || e.Id == q.EmpresaId)
                .Where(e => string.IsNullOrWhiteSpace(q.Busqueda)
                    || TextoDeBusqueda.Contiene(e.RazonSocial, q.Busqueda))
                .Where(e => q.ClienteEmpresarialId is null || ClientesAlcanzados(e.Id).Any(c => c.Id == q.ClienteEmpresarialId))
                .Where(e => EstadoDocumentalFiltro.Coincide(e.EstadoDocumental, q.EstadoDocumental));
            var coincidentes = (q.OrdenarPor == nameof(EmpresaListaDto.ClientePrincipal)
                    ? filtradas.OrderBy(e => ClientePrincipalDe(e) is null).ThenBy(ClientePrincipalDe, StringComparer.Ordinal)
                        .ThenBy(e => e.RazonSocial, StringComparer.Ordinal).ThenBy(e => e.Id)
                    : filtradas.OrderBy(e => e.RazonSocial, StringComparer.Ordinal).ThenBy(e => e.Id))
                .ToList();

            // Como el handler: sin pedir el desglose, las filas llegan sin incidencias; sin pedir el Cliente principal, sin él.
            var pagina = coincidentes.Skip((q.Pagina - 1) * q.TamanoPagina).Take(q.TamanoPagina)
                .Select(e => q.ConDesgloseDocumental ? e : e with { Incidencias = [] })
                .Select(e => q.ConClientePrincipal ? e with { ClientePrincipal = ClientePrincipalDe(e) } : e)
                .ToList();
            return new ResultadoPaginado<EmpresaListaDto>(pagina, coincidentes.Count, q.Pagina, q.TamanoPagina);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            Task.CompletedTask;

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            Task.FromResult<object?>(null);

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    /// <summary>La persona que mira la pantalla: la misma en todas las lecturas, como en una sesión real.</summary>
    private static readonly Guid Yo = Guid.NewGuid();

    /// <summary>El rol efectivo de quien mira, el mismo que <c>ConRolDeEscritura</c> pone en el principal.</summary>
    private string RolEfectivo { get; set; } = "Administrador";

    private sealed class UsuarioActualFalso(string rol) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Yo);
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(rol);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    private SeleccionEmpresaGestionadaDePrueba Seleccion { get; set; } = new();

    private void Registrar(MediatorFalso mediador)
    {
        Services.AddScoped<IMediator>(_ => mediador);
        Services.AddScoped<ToastService>();
        Services.AddScoped<ITenantActual>(_ => Seleccion);
        // Empresas pinta con IStringLocalizer<TextosEmpresas> (la «Vista rápida» del menú de fila).
        Services.AddLocalization();
        Services.AddScoped<ContextWorkspaceService>();
        Services.AddScoped<ICurrentUserService>(_ => new UsuarioActualFalso(RolEfectivo));
        Services.AddSingleton(Doble.De<CaeManager.Application.Common.ICriterioDeOutbound>(false));
        Services.AddScoped<IValidator<CrearEmpresaCommand>>(_ => new InlineValidator<CrearEmpresaCommand>());
    }

    /// <param name="url">Ruta relativa con la que se abre la página: los filtros son [SupplyParameterFromQuery].</param>
    private IRenderedComponent<Empresas> Renderizar(MediatorFalso mediador, string url = "empresas")
    {
        Registrar(mediador);
        Services.GetRequiredService<NavigationManager>().NavigateTo(url);

        var cut = Render<Empresas>();
        cut.WaitForAssertion(() => cut.Markup.Should().NotContain("aria-busy=\"true\""));
        return cut;
    }

    [Fact]
    public async Task La_primera_consulta_usa_la_busqueda_recibida_mientras_se_cargaba_el_selector()
    {
        var e = ConClientes();
        var selector = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        e.Mediador.Retener = q => q is ObtenerClientesParaSelectorQuery ? selector.Task : null;
        Registrar(e.Mediador);
        Navegacion.NavigateTo("empresas");
        var cut = Render<Empresas>();
        cut.WaitForAssertion(() => e.Mediador.Enviadas.OfType<ObtenerClientesParaSelectorQuery>().Should().ContainSingle());
        await cut.InvokeAsync(() => Navegacion.NavigateTo($"empresas?q=Aragon&cliente={e.Umbrella.Id}"));
        cut.WaitForState(() => cut.Instance.TerminoBusquedaInicial == "Aragon");
        cut.FindAll("a[data-keytip=X]").Should().BeEmpty();

        selector.SetResult(e.Mediador.ClientesVisibles.ToList());
        cut.WaitForAssertion(() => cut.Find("a[data-keytip=X]").GetAttribute("href").Should().Contain("q=Aragon"));
        var consulta = e.Mediador.Enviadas.OfType<ObtenerEmpresasQuery>().Should().ContainSingle().Which;
        consulta.Busqueda.Should().Be("Aragon");
        consulta.ClienteEmpresarialId.Should().Be(e.Umbrella.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Si_falla_el_selector_de_Clientes_se_conserva_el_filtro_hasta_reintentar_o_quitarlo(bool reintentar)
    {
        var e = ConClientes();
        e.Mediador.Retener = q => q is ObtenerClientesParaSelectorQuery
            ? Task.FromException<object>(new InvalidOperationException()) : null;
        var criterio = $"cliente={e.Umbrella.Id}";
        var cut = Renderizar(e.Mediador, $"empresas?{criterio}");

        ConsultasDeLista(e.Mediador).Should().Be(0);
        Navegacion.Uri.Should().Contain(criterio);
        cut.Find("a[data-keytip=X]").GetAttribute("href").Should().Contain(criterio);
        cut.Find(".estado-vacio-accion button").Click();
        ConsultasDeLista(e.Mediador).Should().Be(0);

        if (reintentar)
        {
            e.Mediador.Retener = null;
            cut.Find(".estado-vacio-accion button").Click();
            UltimaConsulta(e.Mediador).ClienteEmpresarialId.Should().Be(e.Umbrella.Id);
            cut.Find(".chip-filtro").TextContent.Should().Contain(e.Umbrella.RazonSocial);
            cut.FindAll(".tarjeta-fila-acordeon").Should().ContainSingle();
        }
        else
        {
            cut.Find(".chip-filtro-quitar").Click();
            Navegacion.Uri.Should().NotContain("cliente=");
            UltimaConsulta(e.Mediador).ClienteEmpresarialId.Should().BeNull();
        }
    }

    private NavigationManager Navegacion => Services.GetRequiredService<NavigationManager>();

    private static EmpresaListaDto Empresa(
        string razonSocial, string? cif = "B-48.220.917", EstadoDocumento? estado = null,
        int? cumplimiento = null, int detecciones = 0) =>
        new(Guid.NewGuid(), razonSocial, cif, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            estado, cumplimiento, detecciones);

    private static ClienteDeEmpresaDto ClienteEmpresarial(string razonSocial, string cif) => new(Guid.NewGuid(), razonSocial, cif);

    private static ObtenerEmpresasQuery UltimaConsulta(MediatorFalso mediador) =>
        mediador.Enviadas.OfType<ObtenerEmpresasQuery>().Last();

    private static int ConsultasDeLista(MediatorFalso mediador) =>
        mediador.Enviadas.OfType<ObtenerEmpresasQuery>().Count();

    private static int ConsultasDeClientes(MediatorFalso mediador) =>
        mediador.Enviadas.OfType<ObtenerClientesDeEmpresaQuery>().Count();

    private static List<string> TextosDeLosChips(IRenderedComponent<Empresas> cut) =>
        cut.FindAll(".barra-filtros-pastillas .chip-filtro").Select(c => c.TextContent.Trim()).ToList();

    /// <summary>El disparador de la pastilla de filtro de ese nombre (sin valor: la etiqueta; con valor: «etiqueta: opción»).</summary>
    private static IElement Pastilla(IRenderedComponent<Empresas> cut, string etiqueta) =>
        cut.FindAll(".barra-filtros-pastillas .menu-acciones-disparador-pastilla")
            .Single(b => b.GetAttribute("aria-label") is { } nombre && (nombre == etiqueta || nombre.StartsWith(etiqueta + ": ", StringComparison.Ordinal)));

    private static async Task ElegirEnLaPastilla(IRenderedComponent<Empresas> cut, string etiqueta, string opcion)
    {
        await Pastilla(cut, etiqueta).ClickAsync(new MouseEventArgs());
        await cut.FindAll(".barra-filtros-pastillas [role=menuitemradio]")
            .Single(i => i.TextContent.Trim() == opcion).ClickAsync(new MouseEventArgs());
    }

    /// <summary>Marca o desmarca un botón de la franja de estado por su rótulo («Vencidos», «Por vencer»…).</summary>
    private static Task AlternarEnLaFranja(IRenderedComponent<Empresas> cut, string rotulo) =>
        cut.BotonDeFranja(rotulo).ClickAsync(new MouseEventArgs());

    /// <summary>El conmutador ☑ de la cabecera (nombre accesible «Selección múltiple»).</summary>
    private static Task AlternarSeleccionMultiple(IRenderedComponent<Empresas> cut) =>
        cut.Find(".cabecera-pagina button[aria-pressed]").ClickAsync(new MouseEventArgs());

    // ------------------------------------- Clientes empresariales: solo en la fila desplegada (#810)

    /// <summary>
    /// Sin columna «Presta servicio a» (decisión del propietario, 2026-10-08): la lista plegada no nombra a
    /// ningún Cliente empresarial ni pregunta por ellos. Solo la fila desplegada los pide, una vez y por la
    /// consulta que aplica el alcance de gestión.
    /// </summary>
    /// <summary>
    /// La página monta la cabecera «Gestor CAE» con sus dos consultas. Sin datos en ninguna no
    /// pinta nada, tampoco un aviso de error por una consulta que el doble no conozca.
    /// </summary>
    [Fact]
    public void La_pagina_no_pinta_la_cabecera_Gestor_CAE_si_sus_dos_consultas_salen_vacias()
    {
        Seleccion = new SeleccionEmpresaGestionadaDePrueba(Guid.NewGuid()); // con Tenant activo, la cabecera pregunta
        Renderizar(new MediatorFalso()).FindAll(".cabecera-gestor-cae").Should().BeEmpty();
    }

    /// <summary>Control positivo del anterior: con la lectura del Administrador del Tenant propietario, la página la pinta.</summary>
    [Fact]
    public void La_pagina_pinta_el_Operador_CAE_que_devuelve_la_lectura_del_Administrador_del_Tenant_propietario()
    {
        var tenant = Guid.NewGuid();
        Seleccion = new SeleccionEmpresaGestionadaDePrueba(tenant);
        var mediador = new MediatorFalso();
        mediador.CarterasComoPropietario.Add(new CarterasDeOperacion(
            Guid.NewGuid(), tenant, string.Empty,
            new PersonaConCartera(Guid.NewGuid(), "Marta Ibarra", "GestorCae", null), [], "Prevención Levante"));

        var cabecera = Renderizar(mediador).Find(".cabecera-gestor-cae");

        cabecera.QuerySelector("[data-gestor-cae='operador'] strong")!.TextContent.Trim().Should().Be("Prevención Levante");
        cabecera.QuerySelector("[data-gestor-cae='principal'] strong")!.TextContent.Trim().Should().Be("Marta Ibarra");
    }

    /// <summary>
    /// Sin columna «Presta servicio a» (decisión del propietario, 2026-10-08) ni Clientes en la fila desplegada
    /// (decisión de Chris, 2026-10-18): ni plegada ni desplegada la lista nombra a un Cliente empresarial o
    /// pregunta por ellos. Los Clientes salen solo en el filtro y la agrupación, con el alcance que aplica el
    /// handler.
    /// </summary>
    [Fact]
    public async Task Ni_plegada_ni_desplegada_la_lista_nombra_ni_pide_Clientes_empresariales()
    {
        var mediador = new MediatorFalso();
        var norte = Empresa("Montajes Norte S.L.");
        mediador.Almacen.Add(norte);
        mediador.ClientesDe[norte.Id] = [ClienteEmpresarial("Orion Cliente S.L.", "B10000016")];
        var cut = Renderizar(mediador);

        cut.Find(".cabecera-columnas-empresas").TextContent.Should().NotContain("Presta servicio");
        cut.Markup.Should().NotContain("Orion Cliente S.L.").And.NotContain("B10000016");

        await cut.Find(".boton-expandir-fila").ClickAsync(new MouseEventArgs());

        cut.Find(".tarjeta-fila-acordeon-contenido").TextContent.Should().NotContain("Orion Cliente S.L.");
        cut.Markup.Should().NotContain("Orion Cliente S.L.").And.NotContain("B10000016");
        cut.FindAll(".titulo-clientes-empresa").Should().BeEmpty();
        ConsultasDeClientes(mediador).Should().Be(0, "la fila desplegada ya no pregunta por los Clientes de nadie");
    }

    /// <summary>
    /// La lista a 375 px (hoy una tabla de 893 px con «Cumplimiento» y «Estado documental» fuera de pantalla) se
    /// recoloca por CSS: cada celda de la fila se coloca por su clase, no por su posición, porque la casilla de la
    /// selección múltiple desplaza todas. Este test fija que las clases existen; que la lista no desborda lo mide
    /// EmpresasCabeceraAlineadaE2ETests, porque en bUnit no hay maquetación. Como la cabecera de columnas desaparece,
    /// «Cumplimiento» y «Detecciones» llevan su propio rótulo (oculto en escritorio por CSS). El guion de «sin
    /// detecciones» lleva su marca para poder ocultarse y solo él: con detecciones la pastilla sigue visible.
    /// </summary>
    [Fact]
    public void Cada_celda_de_la_fila_lleva_la_clase_con_la_que_la_lista_se_recoloca_en_pantallas_estrechas()
    {
        var mediador = new MediatorFalso();
        mediador.Almacen.Add(Empresa("Montajes Norte S.L.", cumplimiento: 80));
        mediador.Almacen.Add(Empresa("Aislamientos Sur S.L.", detecciones: 2));
        var cut = Renderizar(mediador);

        foreach (var razonSocial in new[] { "Montajes Norte S.L.", "Aislamientos Sur S.L." })
        {
            var fila = Tarjeta(cut, razonSocial).QuerySelector(".tarjeta-fila-acordeon-cabecera")!;
            foreach (var clase in new[] { "celda-estado-empresa", "celda-cumplimiento-empresa", "celda-detecciones-empresa", "celda-acciones-empresa" })
                fila.QuerySelector(":scope > ." + clase).Should().NotBeNull($"«{razonSocial}» necesita la celda .{clase}");
        }

        Tarjeta(cut, "Montajes Norte S.L.").QuerySelector(".celda-detecciones-vacia")
            .Should().NotBeNull("sin detecciones, el guion lleva la marca que lo oculta en pantallas estrechas");
        var conDetecciones = Tarjeta(cut, "Aislamientos Sur S.L.");
        conDetecciones.QuerySelector(".celda-detecciones-vacia").Should().BeNull();
        conDetecciones.QuerySelector(".celda-detecciones-empresa .badge-deteccion").Should().NotBeNull();
        conDetecciones.QuerySelector(".celda-detecciones-empresa .rotulo-celda-empresa")!.TextContent.Trim().Should().Be("Detecciones");
        Tarjeta(cut, "Montajes Norte S.L.").QuerySelector(".celda-cumplimiento-empresa .rotulo-celda-empresa")!.TextContent.Trim().Should().Be("Cumplimiento de sus Trabajadores");
    }

    // ------------------------------------------------------------------ Cabecera

    /// <summary>
    /// Rediseño de listados, fase 1: cabecera de una línea con el contador, el ☑, el «⋯» con
    /// «Exportar a Excel» y la primaria. Sin antetítulo ni rótulo de la empresa gestionada.
    /// </summary>
    [Fact]
    public void La_cabecera_es_de_una_linea_con_contador_seleccion_exportacion_y_primaria()
    {
        var cut = Renderizar(new MediatorFalso { Almacen = { Empresa("Refrielectric S.A."), Empresa("Montajes Ebro S.L.") } });

        var cabecera = cut.Find("header.cabecera-pagina");
        cabecera.QuerySelector("h1.titulo-pagina")!.TextContent.Trim().Should().Be("Empresas");
        cut.Find(".cabecera-pagina .cabecera-listado-contador").TextContent.Trim().Should().Be("2");
        cut.Find(".cabecera-pagina button[aria-pressed]").GetAttribute("aria-label").Should().Be("Selección múltiple");
        cut.FindAll(".cabecera-empresa-activa").Should().BeEmpty();

        var acciones = cabecera.QuerySelector(".acciones-cabecera")!;
        acciones.QuerySelectorAll("a.cabecera-listado-icono").Should().ContainSingle().Which.GetAttribute("aria-label").Should().Be("Exportar a Excel");
        acciones.QuerySelectorAll("button").Select(b => b.GetAttribute("aria-label") ?? b.TextContent.Trim())
            .Should().Equal("Selección múltiple", "Atajos de teclado", "Más acciones", "+ Nueva empresa");

        cut.FindAll("header.cabecera-pagina .menu-acciones").Should().ContainSingle();
        cut.Find("header.cabecera-pagina a[data-keytip=X]").GetAttribute("href").Should().Be("/empresas/exportar.xlsx");
    }

    [Fact]
    public void El_buscador_es_Filtrar_esta_pantalla_y_promete_razon_social_o_CIF()
    {
        var cut = Renderizar(new MediatorFalso { Almacen = { Empresa("Refrielectric S.A.") } });

        var buscador = cut.Find(".barra-filtros-pastillas input[type=text]");
        buscador.GetAttribute("placeholder").Should().Be("Filtrar esta pantalla: razón social o CIF",
            "ObtenerEmpresasQuery busca en los dos; los E2E usan este texto");
        buscador.GetAttribute("aria-label").Should().Be("Filtrar esta pantalla");
        buscador.HasAttribute("data-filtro-pantalla").Should().BeTrue("es lo que enfoca la tecla f (atajos-lista.js)");
    }

    /// <summary>El título lo sigue decidiendo el perfil de vocabulario del tenant, como antes de Gen 2.</summary>
    [Fact]
    public void Con_el_perfil_ClienteDirecto_el_titulo_de_la_cabecera_es_Mi_empresa()
    {
        var cut = Renderizar(new MediatorFalso { Perfil = PerfilVocabularioTenant.ClienteDirecto, Almacen = { Empresa("Refrielectric S.A.") } });

        cut.Find("header.cabecera-pagina h1.titulo-pagina").TextContent.Trim().Should().Be("Mi empresa");
    }

    /// <summary>
    /// Decisión del propietario 2026-09-28: un usuario que no es del Tenant propietario (Operador CAE
    /// externo en un Tenant beneficiario Cliente Directo) ve una lista ajena, no «Mi empresa».
    /// </summary>
    [Fact]
    public void Con_perfil_ClienteDirecto_pero_usuario_de_otro_Tenant_el_titulo_es_Empresas()
    {
        var cut = Renderizar(new MediatorFalso
        {
            Perfil = PerfilVocabularioTenant.ClienteDirecto,
            EsDelPropioTenant = false,
            Almacen = { Empresa("Refrielectric S.A.") }
        });

        cut.Find("header.cabecera-pagina h1.titulo-pagina").TextContent.Trim().Should().Be("Empresas");
    }

    [Fact]
    public async Task Nueva_empresa_de_la_cabecera_abre_el_drawer_de_alta()
    {
        var cut = Renderizar(new MediatorFalso { Almacen = { Empresa("Refrielectric S.A.") } });
        cut.FindAll(".drawer-panel").Should().BeEmpty("punto de partida: el drawer está cerrado");

        await cut.FindAll("header.cabecera-pagina .acciones-cabecera button").Single(b => b.TextContent.Trim() == "+ Nueva empresa").ClickAsync(new MouseEventArgs());

        cut.Find(".drawer-panel h2").TextContent.Trim().Should().Be("Nueva empresa");
    }

    // ------------------------------------------------------- Barra de filtros

    /// <summary>
    /// El estado documental ya no es la pastilla «Documentación»: es la franja de estado. Empieza en «Todos», y
    /// marcar un botón viaja en la consulta y en la URL y lo deja marcado; el estado no pinta chip. Un segundo
    /// botón se suma, y «Por vencer» manda Urgente y Próximo a la vez.
    /// </summary>
    [Fact]
    public async Task La_franja_de_estado_empieza_en_Todos_viaja_en_la_consulta_y_en_la_url_y_marca_su_boton()
    {
        var mediador = new MediatorFalso
        {
            Almacen =
            {
                Empresa("Refrielectric S.A.", estado: EstadoDocumento.Vencido),
                Empresa("Montajes Ebro S.L.", estado: EstadoDocumento.Vigente),
                Empresa("Grúas Aldapa S.L.", estado: EstadoDocumento.Proximo)
            }
        };
        var cut = Renderizar(mediador);
        cut.FindAll(".barra-filtros-pastillas .menu-acciones-disparador-pastilla").Select(p => p.GetAttribute("aria-label"))
            .Should().NotContain("Documentación", "el estado documental se filtra en la franja, no en una pastilla");
        // «Pendiente»: un requisito obligatorio de Empresa incumplido en un Centro donde opera (regla del 2026-10-23).
        cut.RotulosDeFranja().Should().Equal("Todos", "Vencidos", "Pendiente", "Vencido · en tolerancia", "Por vencer", "Sin confirmar", "Sin incidencias");
        cut.MarcadosEnFranja().Should().Equal("Todos");
        UltimaConsulta(mediador).ConRecuentosPorEstado.Should().BeTrue("sin pedirlos, la franja no tendría cifras");

        await AlternarEnLaFranja(cut, "Vencidos");

        UltimaConsulta(mediador).EstadoDocumental.Should().Be(nameof(EstadoDocumento.Vencido));
        Navegacion.Uri.Should().EndWith("estado=Vencido");
        cut.WaitForAssertion(() => cut.MarcadosEnFranja().Should().Equal("Vencidos"));
        TextosDeLosChips(cut).Should().BeEmpty("el estado se ve en la franja, no como chip");
        cut.FindAll(".enlace-nombre-fila").Select(b => b.TextContent.Trim()).Should().Equal(["Refrielectric S.A."]);

        await AlternarEnLaFranja(cut, "Por vencer");

        UltimaConsulta(mediador).EstadoDocumental.Should().Be("Vencido,Urgente,Proximo");
        Uri.UnescapeDataString(Navegacion.Uri).Should().EndWith("estado=Vencido,Urgente,Proximo");
        cut.WaitForAssertion(() => cut.MarcadosEnFranja().Should().Equal("Vencidos", "Por vencer"));
        cut.FindAll(".enlace-nombre-fila").Select(b => b.TextContent.Trim()).Should().Equal(["Grúas Aldapa S.L.", "Refrielectric S.A."]);
    }

    /// <summary>
    /// La búsqueda sale como chip dentro de la barra, junto a «Limpiar todo»; el estado que llega de la URL se
    /// ve marcado en la franja.
    /// </summary>
    [Fact]
    public void Los_filtros_activos_y_Limpiar_todo_viven_dentro_de_la_barra_de_filtros_y_el_estado_en_la_franja()
    {
        var cut = Renderizar(new MediatorFalso { Almacen = { Empresa("Refrielectric S.A.", estado: EstadoDocumento.Vencido) } },
            "empresas?q=Refri&estado=Vencido");

        var tarjeta = cut.Find(".barra-filtros-pastillas");
        tarjeta.QuerySelectorAll(".chip-filtro").Select(c => c.TextContent.Trim())
            .Should().ContainSingle("el estado ya no tiene chip").Which.Should().Contain("Refri");
        tarjeta.QuerySelector("button.limpiar-filtros-barra")!.TextContent.Trim().Should().Be("Limpiar todo");
        cut.MarcadosEnFranja().Should().Equal("Vencidos");
    }

    /// <summary>
    /// El estado no tiene chip pero sigue contando como filtro activo: con solo el estado marcado, «Limpiar todo»
    /// aparece y lo quita de la consulta y de la URL.
    /// </summary>
    [Fact]
    public async Task Con_solo_el_estado_marcado_Limpiar_todo_aparece_y_lo_quita()
    {
        var mediador = new MediatorFalso { Almacen = { Empresa("Refrielectric S.A.", estado: EstadoDocumento.Vencido) } };
        var cut = Renderizar(mediador, "empresas?estado=Vencido");
        TextosDeLosChips(cut).Should().BeEmpty("control: el estado no pinta chip");
        UltimaConsulta(mediador).EstadoDocumental.Should().Be(nameof(EstadoDocumento.Vencido), "control: el estado de la URL filtra");

        await cut.Find(".barra-filtros-pastillas button.limpiar-filtros-barra").ClickAsync(new MouseEventArgs());

        Navegacion.Uri.Should().NotContain("estado=");
        UltimaConsulta(mediador).EstadoDocumental.Should().BeNull();
        cut.WaitForAssertion(() => cut.MarcadosEnFranja().Should().Equal("Todos"));
    }

    /// <summary>
    /// «Limpiar todo» quita los dos filtros de la consulta y de la URL con UNA
    /// sola navegación y UNA sola consulta. Escribir la URL en dos pasos
    /// dejaba entre ellos una URL con <c>estado</c> todavía puesto, que
    /// OnParametersSetAsync leía como un cambio de fuera: reponía el filtro y
    /// lanzaba consultas de más.
    /// </summary>
    [Fact]
    public async Task Limpiar_todo_quita_los_dos_filtros_de_la_consulta_y_de_la_url_con_una_sola_consulta()
    {
        var mediador = new MediatorFalso
        {
            Almacen = { Empresa("Refrielectric S.A.", estado: EstadoDocumento.Vencido), Empresa("Montajes Ebro S.L.") }
        };
        var cut = Renderizar(mediador, "empresas?q=Refri&estado=Vencido");
        Navegacion.Uri.Should().Contain("estado=Vencido", "es el punto de partida de este caso");
        cut.MarcadosEnFranja().Should().Equal(["Vencidos"], "es el punto de partida de este caso");
        var consultasAntes = ConsultasDeLista(mediador);

        await cut.Find(".barra-filtros-pastillas button.limpiar-filtros-barra").ClickAsync(new MouseEventArgs());

        Navegacion.Uri.Should().NotContain("q=").And.NotContain("estado=");
        (ConsultasDeLista(mediador) - consultasAntes).Should().Be(1, "quitar los dos filtros es una sola pregunta nueva");
        var consulta = UltimaConsulta(mediador);
        consulta.Busqueda.Should().BeNull();
        consulta.EstadoDocumental.Should().BeNull();
        cut.WaitForAssertion(() => cut.FindAll(".chip-filtro").Should().BeEmpty());
        cut.MarcadosEnFranja().Should().Equal("Todos");
        cut.Find(".paginador-pie-listado .paginador-texto").TextContent.Trim().Should().Be("Mostrando 2 de 2");
    }

    // ------------------------------------------------------------------ Conteo

    [Fact]
    public void Sin_filtros_el_conteo_dice_cuantas_se_ven_de_cuantas_hay_sin_hablar_de_filtros()
    {
        var cut = Renderizar(new MediatorFalso { Almacen = { Empresa("Refrielectric S.A."), Empresa("Montajes Ebro S.L.") } });

        cut.Find(".paginador-pie-listado .paginador-texto").TextContent.Trim().Should().Be("Mostrando 2 de 2");
    }

    /// <summary>25 empresas con 20 por página: se ven 20 de 25. Si el conteo usara el total en los dos lados diría «25 de 25».</summary>
    [Fact]
    public void Con_mas_empresas_que_la_pagina_el_conteo_distingue_las_que_se_ven_del_total()
    {
        var mediador = new MediatorFalso();
        for (var i = 1; i <= 25; i++)
            mediador.Almacen.Add(Empresa($"Empresa {i:00}"));
        var cut = Renderizar(mediador);

        cut.Find(".paginador-pie-listado .paginador-texto").TextContent.Trim().Should().Be("Mostrando 20 de 25");
    }

    [Fact]
    public void Con_filtros_el_conteo_dice_que_el_total_es_el_de_las_coincidencias()
    {
        var cut = Renderizar(new MediatorFalso { Almacen = { Empresa("Refrielectric S.A."), Empresa("Montajes Ebro S.L.") } },
            "empresas?q=Refri");

        cut.Find(".paginador-pie-listado .paginador-texto").TextContent.Trim().Should().Be("Mostrando 1 de 1");
    }

    [Fact]
    public async Task El_texto_del_buscador_viaja_en_la_consulta_y_en_la_url()
    {
        var mediador = new MediatorFalso { Almacen = { Empresa("Refrielectric S.A.") } };
        var cut = Renderizar(mediador);

        await cut.Find(".barra-filtros-pastillas input[type=text]").InputAsync(new ChangeEventArgs { Value = "B48220" });

        cut.WaitForAssertion(() => UltimaConsulta(mediador).Busqueda.Should().Be("B48220"));
        Navegacion.Uri.Should().Contain("q=B48220");
    }

    // ---------------------------------------------------------- Paginación

    /// <summary>
    /// Rediseño de listados, fase 1 (mismo criterio que Clientes): con 20 o menos no hay nada
    /// que paginar y el paginador no se pinta; con más, sí. Control positivo: el mismo arnés
    /// con 21 empresas lo pinta.
    /// </summary>
    [Theory]
    [InlineData(20, false)]
    [InlineData(21, true)]
    public void El_pie_siempre_aparece_y_la_navegacion_solo_con_mas_de_una_pagina(int empresas, bool conPaginador)
    {
        var mediador = new MediatorFalso();
        for (var i = 1; i <= empresas; i++)
            mediador.Almacen.Add(Empresa($"Empresa {i:00}"));

        var cut = Renderizar(mediador);

        cut.FindAll(".paginador-inicio button").Should().HaveCount(conPaginador ? 2 : 0, "la navegación solo existe con más de una página");
        cut.Find(".paginador-opciones-tamano").Should().NotBeNull();
        var tarjeta = cut.Find(".tarjeta-listado");
        tarjeta.QuerySelector(".tarjeta-listado-contenido .marco-lista-empresas").Should().NotBeNull();
        cut.Find(".paginador-centro .leyenda-atajos-lista").Should().NotBeNull();
    }

    // ------------------------------------------------------------------- Filas

    /// <summary>
    /// Filas con problema (rediseño de listados, fase 1): falta o vence un documento → tinte de
    /// peligro; urgente → de aviso; el resto, sin tinte. Mismo criterio que Clientes empresariales.
    /// </summary>
    [Fact]
    public void Las_filas_con_documentos_vencidos_faltantes_o_urgentes_van_tintadas()
    {
        var cut = Renderizar(new MediatorFalso
        {
            Almacen =
            {
                Empresa("A Vencida S.L.", estado: EstadoDocumento.Vencido),
                Empresa("B Faltante S.L.", estado: EstadoDocumento.Faltante),
                Empresa("C Urgente S.L.", estado: EstadoDocumento.Urgente),
                Empresa("D Vigente S.L.", estado: EstadoDocumento.Vigente),
                Empresa("E Sin documentos S.L."),
            }
        });

        string Tinte(string nombre)
        {
            var clases = cut.FindAll(".tarjeta-fila-acordeon").Single(f => f.TextContent.Contains(nombre)).ClassList;
            return clases.Contains("fila-tintada-peligro") ? "peligro" : clases.Contains("fila-tintada-aviso") ? "aviso" : "ninguno";
        }

        Tinte("A Vencida").Should().Be("peligro");
        Tinte("B Faltante").Should().Be("peligro");
        Tinte("C Urgente").Should().Be("aviso");
        Tinte("D Vigente").Should().Be("ninguno");
        Tinte("E Sin documentos").Should().Be("ninguno");
    }

    /// <summary>Todo arranca contraído; «Expandir todo» vive en la fila de los filtros y alterna su rótulo.</summary>
    [Fact]
    public async Task Todo_arranca_contraido_y_Expandir_todo_vive_en_la_barra_de_filtros()
    {
        var cut = Renderizar(new MediatorFalso { Almacen = { Empresa("Refrielectric S.A."), Empresa("Montajes Ebro S.L.") } });
        cut.FindAll(".boton-expandir-fila").Select(b => b.GetAttribute("aria-expanded")).Should().Equal("false", "false");

        var boton = cut.FindAll(".barra-filtros-pastillas .barra-herramientas-lista button").Single(b => b.TextContent.Contains("todo", StringComparison.Ordinal));
        boton.TextContent.Trim().Should().Be("Expandir todo");
        cut.FindAll(".cabecera-pagina button[aria-pressed]").Should().ContainSingle("la selección múltiple vive en la cabecera, como en la maqueta de Design de 2026-10-18");

        await boton.ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.FindAll(".boton-expandir-fila").Select(b => b.GetAttribute("aria-expanded")).Should().Equal("true", "true"));
        cut.FindAll(".barra-herramientas-lista button").Select(b => b.TextContent.Trim()).Should().Contain("Contraer todo");
    }

    [Fact]
    public async Task El_chevron_dice_si_muestra_u_oculta_los_documentos_pendientes_de_la_empresa()
    {
        var cut = Renderizar(new MediatorFalso { Almacen = { Empresa("Refrielectric S.A.") } });
        var chevron = cut.Find(".boton-expandir-fila");
        chevron.GetAttribute("aria-label").Should().Be("Ver los documentos pendientes de Refrielectric S.A.");
        chevron.GetAttribute("aria-expanded").Should().Be("false");

        await chevron.ClickAsync(new MouseEventArgs());

        var abierto = cut.Find(".boton-expandir-fila");
        abierto.GetAttribute("aria-label").Should().Be("Ocultar los documentos pendientes de Refrielectric S.A.");
        abierto.GetAttribute("aria-expanded").Should().Be("true");
    }

    [Fact]
    public async Task Con_seleccion_multiple_la_casilla_de_cada_fila_dice_a_que_empresa_marca()
    {
        var cut = Renderizar(new MediatorFalso { Almacen = { Empresa("Aislamientos Nervión S.L."), Empresa("Refrielectric S.A.") } });

        await AlternarSeleccionMultiple(cut);

        cut.FindAll(".tarjeta-fila-acordeon-cabecera input[type=checkbox]").Select(c => c.GetAttribute("aria-label"))
            .Should().Equal(["Seleccionar Aislamientos Nervión S.L.", "Seleccionar Refrielectric S.A."]);
    }

    /// <summary>
    /// Sin cumplimiento calculable la barra pinta «—», y su nombre accesible
    /// no puede anunciar un porcentaje: antes decía «% de cumplimiento…» sin
    /// número.
    /// </summary>
    [Fact]
    public void La_barra_de_cumplimiento_no_anuncia_un_porcentaje_que_no_existe()
    {
        var cut = Renderizar(new MediatorFalso
        {
            Almacen = { Empresa("Aislamientos Nervión S.L.", cumplimiento: 72), Empresa("Talleres Berriz S. Coop.", cumplimiento: null) }
        });

        cut.FindAll(".tarjeta-fila-acordeon-cabecera [data-pieza=anillo]")
            .Should().BeEmpty("en los listados el cumplimiento es barra con cifra, no anillo");
        cut.FindAll(".tarjeta-fila-acordeon-cabecera [data-pieza=barra-cumplimiento]").Select(a => a.GetAttribute("aria-label")).Should().Equal(
            [
                "72% de los documentos exigidos a sus Trabajadores en sus Centros, al día",
                "Sin actividad en ningún centro con requisitos aplicables"
            ]);
    }

    [Fact]
    public void El_estado_documental_explica_de_donde_sale_sin_inventar_plazos()
    {
        var cut = Renderizar(new MediatorFalso
        {
            Almacen = { Empresa("Aislamientos Nervión S.L.", estado: EstadoDocumento.Vencido), Empresa("Talleres Berriz S. Coop.") }
        });

        var badges = cut.FindAll(".tarjeta-fila-acordeon-cabecera .badge");
        badges.Select(b => b.TextContent.Trim()).Should().Equal(["Vencido", "Sin documentos"]);
        badges.Select(b => b.GetAttribute("title")).Should().Equal(
            ["Peor estado de vigencia entre sus documentos: Vencido", "Todavía no tiene ningún documento"]);
        badges.Select(b => b.GetAttribute("title")).Should().NotContain(t => t!.Contains("días"),
            "los umbrales de urgente y próximo son configurables: el mockup escribe «7 días» y «30 días», y aquí no se copian");
    }

    [Fact]
    public async Task La_fila_con_la_vista_previa_abierta_se_marca_y_solo_esa()
    {
        var mediador = new MediatorFalso
        {
            Almacen = { Empresa("Aislamientos Nervión S.L."), Empresa("Montajes Ebro S.L.") },
            // El panel de vista previa pide su detalle al abrirse; aquí se deja en
            // vuelo: lo que se observa es la fila, no el panel.
            Retener = p => p is ObtenerEmpresaPorIdQuery ? new TaskCompletionSource<object>().Task : null
        };
        var cut = Renderizar(mediador);
        cut.FindAll(".fila-empresa-en-vista-previa").Should().BeEmpty("sin vista previa abierta no se marca ninguna");

        // La vista previa es el panel del Context Workspace, que se abre con un clic
        // en cualquier punto de la fila.
        await cut.FindAll(".fila-pulsable")[1].ClickAsync(new MouseEventArgs());

        var marcadas = cut.FindAll(".fila-empresa-en-vista-previa");
        marcadas.Should().ContainSingle();
        marcadas[0].QuerySelector(".enlace-nombre-fila")!.TextContent.Trim().Should().Be("Montajes Ebro S.L.");
    }

    /// <summary>
    /// Patrón de listados sin menú «⋯» (2026-10-08): un clic en la fila abre la vista rápida y
    /// a la página Empresa 360 (decisión 2026-09-22: cada 360 tiene página propia) se va con el
    /// icono 360 del final de la fila, que es un enlace real y se puede abrir en otra pestaña.
    /// </summary>
    [Fact]
    public async Task El_clic_en_la_fila_abre_la_vista_rapida_y_el_icono_360_enlaza_a_la_pagina()
    {
        var empresa = Empresa("Refrielectric S.A.");
        var mediador = new MediatorFalso
        {
            Almacen = { empresa },
            Retener = p => p is ObtenerEmpresaPorIdQuery ? new TaskCompletionSource<object>().Task : null
        };
        var cut = Renderizar(mediador);

        cut.FindAll(".lista-filas-acordeon .menu-acciones-disparador").Should().BeEmpty("la fila no lleva menú «⋯»");

        var icono360 = cut.Find(".lista-filas-acordeon a.boton-360-pagina");
        icono360.GetAttribute("href").Should().Be($"/empresas/{empresa.Id}");

        var workspace = Services.GetRequiredService<ContextWorkspaceService>();
        workspace.FrameActual.Should().BeNull("punto de partida: ningún panel abierto");

        await cut.Find(".fila-pulsable").ClickAsync(new MouseEventArgs());

        workspace.FrameActual.Should().Be(new WorkspaceFrame(EntidadWorkspace.Empresa, empresa.Id, "Refrielectric S.A.", "informacion"));
    }

    /// <summary>
    /// El nombre es el destino de teclado del clic en la fila (la fila entera no se alcanza
    /// con Tab): un botón con nombre accesible propio, no un enlace a la página.
    /// </summary>
    [Fact]
    public async Task El_nombre_de_la_fila_es_un_boton_que_abre_la_vista_rapida()
    {
        var empresa = Empresa("Refrielectric S.A.");
        var mediador = new MediatorFalso
        {
            Almacen = { empresa },
            Retener = p => p is ObtenerEmpresaPorIdQuery ? new TaskCompletionSource<object>().Task : null
        };
        var cut = Renderizar(mediador);

        var nombre = cut.Find(".enlace-nombre-fila");
        nombre.TagName.Should().Be("BUTTON");
        nombre.GetAttribute("aria-label").Should().Be("Abrir la vista rápida de Refrielectric S.A.");

        await nombre.ClickAsync(new MouseEventArgs());

        Services.GetRequiredService<ContextWorkspaceService>().FrameActual
            .Should().Be(new WorkspaceFrame(EntidadWorkspace.Empresa, empresa.Id, "Refrielectric S.A.", "informacion"));
    }

    /// <summary>
    /// Los controles de dentro de la fila hacen lo suyo y no dejan subir el clic: copiar el
    /// CIF no abre además la vista rápida.
    /// <para>
    /// El desplegable y la pastilla de detecciones NO se prueban aquí: su propio manejador
    /// repinta la lista, bUnit pierde entonces el manejador de la fila y el test queda en
    /// verde aunque se quite el corte (medido por mutación, 2026-10-09). Esa propiedad la
    /// prueba <c>EmpresasFilaSinMenuE2ETests</c> en un navegador real.
    /// </para>
    /// </summary>
    [Fact]
    public async Task Copiar_el_cif_no_abre_la_vista_rapida()
    {
        const string selector = ".boton-copiar-en-linea";
        var mediador = new MediatorFalso { Almacen = { Empresa("Refrielectric S.A.") } };
        var cut = Renderizar(mediador);

        await cut.Find(".lista-filas-acordeon " + selector).ClickAsync(new MouseEventArgs());

        Services.GetRequiredService<ContextWorkspaceService>().FrameActual
            .Should().BeNull("el clic se queda en el control; solo el resto de la fila abre el panel");
    }

    /// <summary>
    /// La casilla (que reacciona al cambio, no al clic) y el icono 360 (que navega el
    /// navegador) no tienen manejador de clic propio y cortan la subida: bUnit lo dice con
    /// «nadie recibe este clic». Sin el corte, el clic llegaría a la fila —que sí lo
    /// atiende— y no habría excepción.
    /// </summary>
    [Theory]
    [InlineData("input[aria-label='Seleccionar Refrielectric S.A.']")]

    public async Task La_casilla_y_el_icono_360_cortan_el_clic_antes_de_la_fila(string selector)
    {
        var mediador = new MediatorFalso { Almacen = { Empresa("Refrielectric S.A.") } };
        var cut = Renderizar(mediador);
        await AlternarSeleccionMultiple(cut);

        var clic = () => cut.Find(".lista-filas-acordeon " + selector).ClickAsync(new MouseEventArgs());

        await clic.Should().ThrowAsync<MissingEventHandlerException>();
        Services.GetRequiredService<ContextWorkspaceService>().FrameActual.Should().BeNull();
    }

    /// <summary>El CIF se copia con un clic desde la fila, con nombre accesible que dice qué copia.</summary>
    [Fact]
    public void El_cif_de_la_fila_es_copiable_y_una_empresa_sin_cif_no_ofrece_copiar_nada()
    {
        var conCif = Empresa("Refrielectric S.A.");
        var sinCif = Empresa("Montajes Ebro S.L.", cif: null);
        var cut = Renderizar(new MediatorFalso { Almacen = { conCif, sinCif } });

        var copiables = cut.FindAll(".lista-filas-acordeon .boton-copiar-en-linea");
        copiables.Should().ContainSingle("solo hay un CIF que copiar");
        copiables[0].TextContent.Trim().Should().Be(conCif.Cif);
        copiables[0].GetAttribute("aria-label").Should().Be($"Copiar el CIF {conCif.Cif}");
    }

    /// <summary>
    /// Tecla «x»: marcar una fila enciende la selección múltiple. Una fila marcada sin casilla
    /// a la vista sería selección invisible justo antes de «Eliminar seleccionados».
    /// </summary>
    [Fact]
    public async Task La_tecla_x_enciende_la_seleccion_multiple_y_marca_la_fila_enfocada()
    {
        var cut = Renderizar(new MediatorFalso { Almacen = { Empresa("Refrielectric S.A.") } });
        cut.FindAll("input[aria-label='Seleccionar Refrielectric S.A.']").Should().BeEmpty("punto de partida: sin casillas");

        var atajos = cut.FindComponent<AtajosListaTeclado>().Instance;
        await cut.InvokeAsync(() => atajos.RecibirAtajo("j"));
        await cut.InvokeAsync(() => atajos.RecibirAtajo("x"));

        cut.Find("input[aria-label='Seleccionar Refrielectric S.A.']").HasAttribute("checked").Should().BeTrue();
        cut.FindAll(".barra-acciones-lote button").Select(b => b.TextContent.Trim()).Should().Contain("Eliminar seleccionados");
    }

    /// <summary>
    /// Tecla «e»: la vista rápida de la fila enfocada, ya en edición. La petición queda en el
    /// servicio para que el panel la atienda (y solo para esa ficha).
    /// </summary>
    [Fact]
    public async Task La_tecla_e_abre_la_vista_rapida_de_la_fila_enfocada_pidiendo_edicion()
    {
        var empresa = Empresa("Refrielectric S.A.");
        var mediador = new MediatorFalso
        {
            Almacen = { empresa },
            Retener = p => p is ObtenerEmpresaPorIdQuery ? new TaskCompletionSource<object>().Task : null
        };
        var cut = Renderizar(mediador);
        var workspace = Services.GetRequiredService<ContextWorkspaceService>();

        var atajos = cut.FindComponent<AtajosListaTeclado>().Instance;
        await cut.InvokeAsync(() => atajos.RecibirAtajo("e"));
        workspace.FrameActual.Should().BeNull("sin fila enfocada ni panel abierto, «e» no tiene qué editar");

        await cut.InvokeAsync(() => atajos.RecibirAtajo("j"));
        await cut.InvokeAsync(() => atajos.RecibirAtajo("e"));

        workspace.FrameActual.Should().Be(new WorkspaceFrame(EntidadWorkspace.Empresa, empresa.Id, "Refrielectric S.A.", "informacion"));
        workspace.ConsumirEdicionSolicitada(EntidadWorkspace.Empresa, empresa.Id).Should().BeTrue("la edición quedó pedida para esa ficha");
    }

    /// <summary>
    /// Enter sobre la fila enfocada abre el panel, igual que en la lista
    /// Clientes y que antes de existir la página: la tecla de consulta rápida
    /// no se lleva al usuario fuera de la lista.
    /// </summary>
    [Fact]
    public async Task Enter_sobre_la_fila_enfocada_abre_el_panel_sin_salir_de_la_lista()
    {
        var empresa = Empresa("Refrielectric S.A.");
        var mediador = new MediatorFalso
        {
            Almacen = { empresa },
            Retener = p => p is ObtenerEmpresaPorIdQuery ? new TaskCompletionSource<object>().Task : null
        };
        var cut = Renderizar(mediador);
        var navegacion = Services.GetRequiredService<NavigationManager>();
        var rutaAntes = new Uri(navegacion.Uri).AbsolutePath;
        var workspace = Services.GetRequiredService<ContextWorkspaceService>();

        await cut.InvokeAsync(() => cut.FindComponent<AtajosListaTeclado>().Instance.RecibirAtajo("j"));
        await cut.InvokeAsync(() => cut.FindComponent<AtajosListaTeclado>().Instance.RecibirAtajo("Enter"));

        workspace.FrameActual.Should().Be(new WorkspaceFrame(EntidadWorkspace.Empresa, empresa.Id, "Refrielectric S.A.", "informacion"));
        new Uri(navegacion.Uri).AbsolutePath.Should().Be(rutaAntes, "Enter consulta de un vistazo; el nombre es el que navega");
    }

    // ------------------------------------------------------------- Carreras

    /// <summary>
    /// La primera carga (sin filtros) tarda; mientras tanto se filtra por
    /// «Vencido», que responde en seguida sin ninguna. Cuando la vieja llega
    /// con tres empresas, no puede pisar el resultado del filtro vigente.
    /// </summary>
    [Fact]
    public async Task Una_respuesta_lenta_de_la_carga_anterior_no_pisa_el_resultado_del_filtro_nuevo()
    {
        var respuestaVieja = new TaskCompletionSource<object>();
        var retenida = false;
        var mediador = new MediatorFalso
        {
            Almacen = { Empresa("Refrielectric S.A."), Empresa("Montajes Ebro S.L."), Empresa("Grúas Aldapa S.L.") }
        };
        mediador.Retener = p =>
        {
            if (retenida || p is not ObtenerEmpresasQuery) return null;
            retenida = true;
            return respuestaVieja.Task;
        };
        Registrar(mediador);
        Navegacion.NavigateTo("empresas");
        var cut = Render<Empresas>();

        await AlternarEnLaFranja(cut, "Vencidos");
        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Ningún resultado con estos filtros"));

        await cut.InvokeAsync(() => respuestaVieja.SetResult(mediador.Filtrar(new ObtenerEmpresasQuery(null))));

        // Cualquier repintado posterior enseña el estado que dejó la respuesta
        // vieja; se fuerza uno para no depender de cuál llegue.
        cut.Render();

        cut.Markup.Should().Contain("Ningún resultado con estos filtros",
            "la respuesta vieja era de la lista sin filtrar, no de la pregunta vigente");
        cut.FindAll(".tarjeta-fila-acordeon").Should().BeEmpty();
    }

    /// <summary>
    /// Salir de la página cancela la consulta de la lista en curso, y su
    /// respuesta tardía ya no toca un componente retirado. Que el token
    /// quede cancelado demuestra además que el Dispose se ejecutó de verdad:
    /// DisposeComponentsAsync lo llama, cut.Dispose() de bUnit no.
    /// </summary>
    [Fact]
    public async Task Salir_de_la_pagina_cancela_la_carga_de_la_lista_en_curso()
    {
        var respuesta = new TaskCompletionSource<object>();
        var mediador = new MediatorFalso { Almacen = { Empresa("Refrielectric S.A.") } };
        mediador.Retener = p => p is ObtenerEmpresasQuery ? respuesta.Task : null;
        Registrar(mediador);
        Navegacion.NavigateTo("empresas");
        var cut = Render<Empresas>();

        var token = mediador.Tokens[mediador.Enviadas.FindIndex(p => p is ObtenerEmpresasQuery)];
        token.CanBeCanceled.Should().BeTrue("la consulta tiene que llevar el token del ciclo de la página");
        token.IsCancellationRequested.Should().BeFalse();

        await CierreDePagina.CerrarPaginaAsync(cut, this);

        token.IsCancellationRequested.Should().BeTrue("salir de la página cancela la consulta en curso");
        var llegaTarde = () => respuesta.SetResult(mediador.Filtrar(new ObtenerEmpresasQuery(null)));
        llegaTarde.Should().NotThrow("la respuesta tardía no repinta un componente retirado");
    }

    /// <summary>Mientras viaja el alta, un segundo «Guardar» no manda otra: crearía la misma Empresa dos veces.</summary>
    [Fact]
    public async Task Un_segundo_Guardar_mientras_viaja_el_alta_no_manda_otra()
    {
        var respuesta = new TaskCompletionSource<object>();
        var mediador = new MediatorFalso { Retener = p => p is CrearEmpresaCommand ? respuesta.Task : null };
        var cut = Renderizar(mediador);

        await cut.FindAll("header.cabecera-pagina .acciones-cabecera button").Single(b => b.TextContent.Trim() == "+ Nueva empresa").ClickAsync(new MouseEventArgs());
        await cut.InvokeAsync(() => cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Raz\u00f3n social").Instance.ValorChanged.InvokeAsync("Empresa de prueba"));
        await cut.InvokeAsync(() => cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Identificaci\u00f3n fiscal *").Instance.ValorChanged.InvokeAsync("B10380186"));

        var primero = cut.FindAll(".drawer-pie button.boton-espera-boton").Single() /* mientras guarda, su texto es «Guardando…» */.ClickAsync(new MouseEventArgs());
        var segundo = cut.FindAll(".drawer-pie button.boton-espera-boton").Single() /* mientras guarda, su texto es «Guardando…» */.ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<CrearEmpresaCommand>().Should().HaveCount(1, "el segundo clic llega con el alta en vuelo");

        await cut.InvokeAsync(() => respuesta.SetResult(Result.Exito(Guid.NewGuid())));
        await Task.WhenAll(primero, segundo);
    }

    // ------------------------------------------------------ Acción por URL

    /// <summary>
    /// El atajo global «n» navega a <c>/empresas?accion=crear</c> ESTANDO ya en
    /// /empresas: el componente no se recrea. Antes la acción solo se leía al
    /// montar y «n» cambiaba la URL sin abrir nada. Y al cerrar se quita de la
    /// URL, para que un segundo «n» vuelva a abrir el alta.
    /// </summary>
    [Fact]
    public async Task Pedir_crear_por_url_estando_ya_en_la_lista_abre_el_alta_y_se_puede_repetir()
    {
        var cut = Renderizar(new MediatorFalso { Almacen = { Empresa("Refrielectric S.A.") } });
        cut.FindAll(".drawer-panel").Should().BeEmpty("punto de partida");

        await cut.InvokeAsync(() => Navegacion.NavigateTo("empresas?accion=crear"));
        cut.WaitForAssertion(() => cut.Find(".drawer-panel h2").TextContent.Trim().Should().Be("Nueva empresa"));

        await cut.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == "Cancelar").ClickAsync(new MouseEventArgs());
        cut.FindAll(".drawer-panel").Should().BeEmpty();
        Navegacion.Uri.Should().NotContain("accion=", "si se quedara, el siguiente «n» navegaría a la misma URL y no abriría nada");

        await cut.InvokeAsync(() => Navegacion.NavigateTo("empresas?accion=crear"));
        cut.WaitForAssertion(() => cut.Find(".drawer-panel h2").TextContent.Trim().Should().Be("Nueva empresa"));
    }

    /// <summary>«Crear empresa «nombre»» del buscador global (P3-31) sigue llegando con la razón social puesta.</summary>
    [Fact]
    public void Abrir_la_lista_con_accion_crear_y_nombre_abre_el_alta_con_la_razon_social_precargada()
    {
        var cut = Renderizar(new MediatorFalso(), "empresas?accion=crear&nombre=Refrielectric");

        cut.WaitForAssertion(() => cut.Find(".drawer-panel h2").TextContent.Trim().Should().Be("Nueva empresa"));
        cut.Find(".drawer-panel input").GetAttribute("value").Should().Be("Refrielectric");
    }

    /// <summary>
    /// Sin fila enfocada, «e» edita la ficha que esté abierta, aunque su Empresa no esté en la
    /// página (el filtro la dejó fuera o la lista está vacía): el nombre sale del frame abierto
    /// (hallazgo de la revisión puente).
    /// </summary>
    [Fact]
    public async Task La_tecla_e_sin_fila_enfocada_edita_la_ficha_abierta_aunque_no_este_en_la_lista()
    {
        var fueraDeLaLista = Guid.NewGuid();
        var mediador = new MediatorFalso
        {
            Retener = p => p is ObtenerEmpresaPorIdQuery ? new TaskCompletionSource<object>().Task : null
        };
        var cut = Renderizar(mediador);
        var workspace = Services.GetRequiredService<ContextWorkspaceService>();
        await cut.InvokeAsync(() => workspace.AbrirAsync(EntidadWorkspace.Empresa, fueraDeLaLista, "Montajes Ebro S.L.", "documentacion"));

        await cut.InvokeAsync(() => cut.FindComponent<AtajosListaTeclado>().Instance.RecibirAtajo("e"));

        workspace.FrameActual.Should().Be(new WorkspaceFrame(EntidadWorkspace.Empresa, fueraDeLaLista, "Montajes Ebro S.L.", "informacion"));
        workspace.ConsumirEdicionSolicitada(EntidadWorkspace.Empresa, fueraDeLaLista).Should().BeTrue();
    }

    /// <summary>
    /// Una fila que se enfocó y ya no está en la página (cambió el filtro o la página) no es
    /// «la fila enfocada»: «e» edita entonces la ficha abierta, que es lo que el usuario ve.
    /// </summary>
    [Fact]
    public async Task La_tecla_e_no_edita_una_fila_enfocada_que_ya_no_esta_en_la_pagina()
    {
        var enfocada = Empresa("Aislamientos Nervión S.L.");
        var delPanel = Empresa("Refrielectric S.A.");
        var mediador = new MediatorFalso
        {
            Almacen = { enfocada, delPanel },
            Retener = p => p is ObtenerEmpresaPorIdQuery ? new TaskCompletionSource<object>().Task : null
        };
        var cut = Renderizar(mediador);
        var workspace = Services.GetRequiredService<ContextWorkspaceService>();
        var atajos = cut.FindComponent<AtajosListaTeclado>().Instance;
        await cut.InvokeAsync(() => atajos.RecibirAtajo("j"));
        cut.Find(".fila-enfocada .enlace-nombre-fila").TextContent.Trim().Should().Be("Aislamientos Nervión S.L.", "control positivo");

        mediador.Almacen.Remove(enfocada);
        await cut.InvokeAsync(() => Navegacion.NavigateTo("empresas?q=Refrielectric"));
        cut.WaitForAssertion(() => cut.FindAll(".enlace-nombre-fila").Select(n => n.TextContent.Trim())
            .Should().Equal(["Refrielectric S.A."], "control positivo: la fila enfocada salió de la página"));
        await cut.InvokeAsync(() => workspace.AbrirAsync(EntidadWorkspace.Empresa, delPanel.Id, delPanel.RazonSocial, "documentacion"));

        await cut.InvokeAsync(() => atajos.RecibirAtajo("e"));

        workspace.ConsumirEdicionSolicitada(EntidadWorkspace.Empresa, enfocada.Id).Should().BeFalse();
        workspace.ConsumirEdicionSolicitada(EntidadWorkspace.Empresa, delPanel.Id).Should().BeTrue("se edita la ficha que se está viendo");
    }

    /// <summary>
    /// P41b (2026-09-19): la baja de la empresa solo vive aquí, en la lista; la ficha 360 ya no
    /// la ofrece. Y dentro de la lista, solo en la selección múltiple (patrón de listados sin
    /// menú «⋯», 2026-10-08): la fila no la ofrece. Lo que se pierda aquí se pierde en todo el
    /// producto: pide confirmación y manda el lote con ESA fila.
    /// </summary>
    [Fact]
    public async Task Eliminar_solo_esta_en_la_seleccion_multiple_pide_confirmacion_y_manda_esa_fila()
    {
        var mediador = new MediatorFalso { Almacen = { Empresa("Refrielectric S.A."), Empresa("Montajes Ebro S.L.") } };
        var id = mediador.Almacen[0].Id;
        var cut = Renderizar(mediador);

        cut.FindAll(".lista-filas-acordeon button").Select(b => b.TextContent.Trim())
            .Should().NotContain("Eliminar", "la fila no ofrece la baja");

        await AlternarSeleccionMultiple(cut);
        await cut.Find("input[aria-label='Seleccionar Refrielectric S.A.']").ChangeAsync(new ChangeEventArgs { Value = true });
        await cut.FindAll(".barra-acciones-lote button").Single(b => b.TextContent.Trim() == "Eliminar seleccionados")
            .ClickAsync(new MouseEventArgs());

        cut.FindAll("[role=dialog]").Should().NotBeEmpty("el diálogo de confirmación es la barrera");
        mediador.Enviadas.OfType<EliminarEmpresasCommand>().Should().BeEmpty("pulsar «Eliminar seleccionados» no puede borrar sin confirmar");

        await cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Eliminar")
            .ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<EliminarEmpresasCommand>().Single().Ids.Should().Equal([id],
            "se elimina la fila marcada, y solo esa");
        mediador.Enviadas.OfType<EliminarEmpresaCommand>().Should().BeEmpty("la baja individual ya no tiene entrada en la lista");
    }

    /// <summary>
    /// Lo mismo con la baja en lote: la ficha se retira solo si su empresa iba
    /// en el lote; la de otra empresa que se está mirando se queda.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Eliminar_en_lote_retira_la_ficha_abierta_solo_si_su_empresa_iba_en_el_lote(bool ibaEnElLote)
    {
        var elegida = Empresa("Aislamientos Nervión S.L.");
        var otra = Empresa("Refrielectric S.A.");
        var mediador = new MediatorFalso { Almacen = { elegida, otra } };
        var cut = Renderizar(mediador);
        var workspace = Services.GetRequiredService<ContextWorkspaceService>();
        var abierta = ibaEnElLote ? elegida : otra;
        await cut.InvokeAsync(() => workspace.AbrirAsync(EntidadWorkspace.Empresa, abierta.Id, abierta.RazonSocial, "informacion"));
        workspace.EstaAbierto.Should().BeTrue("control positivo: la ficha estaba abierta");

        await AlternarSeleccionMultiple(cut);
        await cut.Find("input[aria-label='Seleccionar Aislamientos Nervión S.L.']").ChangeAsync(new ChangeEventArgs { Value = true });
        await cut.FindAll(".barra-acciones-lote button").Single(b => b.TextContent.Trim() == "Eliminar seleccionados")
            .ClickAsync(new MouseEventArgs());
        await cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Eliminar")
            .ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<EliminarEmpresasCommand>().Single().Ids.Should().Equal([elegida.Id],
            "el caso solo vale si el lote pidió esa empresa y ninguna otra");
        workspace.EstaAbierto.Should().Be(!ibaEnElLote);
    }

    /// <summary>
    /// La guarda de la retirada: si el lote no eliminó NADA, la ficha abierta de
    /// una empresa que iba en él sigue viva (sin esta prueba, quitar el «if» de la
    /// lista dejaría los demás tests en verde).
    /// </summary>
    [Fact]
    public async Task Un_lote_que_no_elimina_nada_no_retira_la_ficha_abierta()
    {
        var elegida = Empresa("Aislamientos Nervión S.L.");
        var mediador = new MediatorFalso { Almacen = { elegida, Empresa("Refrielectric S.A.") }, EliminadosForzados = 0 };
        var cut = Renderizar(mediador);
        var workspace = Services.GetRequiredService<ContextWorkspaceService>();
        await cut.InvokeAsync(() => workspace.AbrirAsync(EntidadWorkspace.Empresa, elegida.Id, elegida.RazonSocial, "informacion"));

        await AlternarSeleccionMultiple(cut);
        await cut.Find("input[aria-label='Seleccionar Aislamientos Nervión S.L.']").ChangeAsync(new ChangeEventArgs { Value = true });
        await cut.FindAll(".barra-acciones-lote button").Single(b => b.TextContent.Trim() == "Eliminar seleccionados")
            .ClickAsync(new MouseEventArgs());
        await cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Eliminar").ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<EliminarEmpresasCommand>().Single().Ids.Should().Equal([elegida.Id],
            "el caso solo vale si el lote pidió esa empresa");
        workspace.EstaAbierto.Should().BeTrue("no cayó nada: no hay nada muerto que retirar");
    }

    /// <summary>
    /// Cliente empresarial, Empresa y Subcontrata son tres fichas del MISMO agregado
    /// y del mismo Guid: la ficha del Cliente empresarial abierta desde la fila de
    /// esta Empresa contraparte (IrAlCliente) se retira al eliminarla desde aquí,
    /// aunque el frame sea de tipo Cliente y el borrado, de tipo Empresa.
    /// </summary>
    [Fact]
    public async Task Eliminar_la_empresa_retira_tambien_su_ficha_abierta_como_cliente_empresarial()
    {
        var empresa = Empresa("Refrielectric S.A.");
        var mediador = new MediatorFalso { Almacen = { empresa } };
        var cut = Renderizar(mediador);
        var workspace = Services.GetRequiredService<ContextWorkspaceService>();
        await cut.InvokeAsync(() => workspace.AbrirAsync(EntidadWorkspace.Cliente, empresa.Id, empresa.RazonSocial, "informacion"));
        workspace.FrameActual!.Tipo.Should().Be(EntidadWorkspace.Cliente, "control positivo: el frame es de tipo Cliente");

        await AlternarSeleccionMultiple(cut);
        await cut.Find("input[aria-label='Seleccionar Refrielectric S.A.']").ChangeAsync(new ChangeEventArgs { Value = true });
        await cut.FindAll(".barra-acciones-lote button").Single(b => b.TextContent.Trim() == "Eliminar seleccionados")
            .ClickAsync(new MouseEventArgs());
        await cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Eliminar").ClickAsync(new MouseEventArgs());

        mediador.Enviadas.OfType<EliminarEmpresasCommand>().Should().ContainSingle("la baja se ejecutó");
        workspace.EstaAbierto.Should().BeFalse("es la misma fila: la ficha del Cliente quedaría viva sobre algo eliminado");
    }

    /// <summary>
    /// Ficha hija cuyo padre se elimina: Cliente empresarial → (clic en su Empresa)
    /// Empresa. Al eliminar el Cliente empresarial desde la lista, el breadcrumb no
    /// puede afirmar una ruta que ya no existe: queda solo la Empresa y «Volver»
    /// no resucita al padre.
    /// </summary>
    [Fact]
    public async Task Eliminar_el_padre_de_una_ficha_abierta_deja_la_hija_sin_resucitar_al_padre()
    {
        var padre = Empresa("Refrielectric S.A.");
        var hija = Empresa("Montajes Ebro S.L.");
        var mediador = new MediatorFalso { Almacen = { padre, hija } };
        var cut = Renderizar(mediador);
        var workspace = Services.GetRequiredService<ContextWorkspaceService>();
        await cut.InvokeAsync(async () =>
        {
            await workspace.AbrirAsync(EntidadWorkspace.Cliente, padre.Id, padre.RazonSocial, "informacion");
            await workspace.NavegarAAsync(EntidadWorkspace.Empresa, hija.Id, hija.RazonSocial, "informacion");
        });
        workspace.Pila.Should().HaveCount(2, "control positivo: hay un padre y una hija");

        await AlternarSeleccionMultiple(cut);
        await cut.Find("input[aria-label='Seleccionar Refrielectric S.A.']").ChangeAsync(new ChangeEventArgs { Value = true });
        await cut.FindAll(".barra-acciones-lote button").Single(b => b.TextContent.Trim() == "Eliminar seleccionados")
            .ClickAsync(new MouseEventArgs());
        await cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Eliminar").ClickAsync(new MouseEventArgs());
        await cut.InvokeAsync(() => workspace.VolverAsync());

        workspace.Pila.Should().ContainSingle().Which.EntidadId.Should().Be(hija.Id,
            "la hija se conserva y el padre eliminado no vuelve con «Volver»");
    }

    /// <summary>
    /// FS-09 (auditoría UX de flujos sin salida, 2026-09-24): el aviso de una
    /// eliminación en lote ofrece «Deshacer», que restaura las empresas que cayeron.
    /// </summary>
    [Fact]
    public async Task Eliminar_en_lote_ofrece_deshacer_que_restaura_solo_las_empresas_eliminadas()
    {
        var elegida = Empresa("Aislamientos Nervión S.L.");
        var superviviente = Empresa("Refrielectric S.A.");
        var mediador = new MediatorFalso { Almacen = { elegida, superviviente } };
        mediador.NoEliminables.Add(superviviente.Id);
        var cut = Renderizar(mediador);

        await AlternarSeleccionMultiple(cut);
        await cut.Find("input[aria-label='Seleccionar Aislamientos Nervión S.L.']").ChangeAsync(new ChangeEventArgs { Value = true });
        await cut.Find("input[aria-label='Seleccionar Refrielectric S.A.']").ChangeAsync(new ChangeEventArgs { Value = true });
        await cut.FindAll(".barra-acciones-lote button").Single(b => b.TextContent.Trim() == "Eliminar seleccionados")
            .ClickAsync(new MouseEventArgs());
        cut.Find("[role=dialog]").TextContent.Should().Contain("Podrás deshacerlo desde el aviso que aparecerá");
        await cut.FindAll("[role=dialog] button").Single(b => b.TextContent.Trim() == "Eliminar")
            .ClickAsync(new MouseEventArgs());

        var aviso = Services.GetRequiredService<ToastService>().Mensajes.Single(m => m.TextoAccion == "Deshacer");
        await cut.InvokeAsync(aviso.OnAccion!);

        mediador.Enviadas.OfType<EliminarEmpresasCommand>().Single().Ids.Should().BeEquivalentTo([elegida.Id, superviviente.Id],
            "el caso solo vale si el superviviente iba en el lote");
        mediador.Enviadas.OfType<RestaurarEmpresaCommand>().Select(c => c.Id).Should().Equal([elegida.Id],
            "se restaura solo lo que el lote eliminó, no lo que pidió");
        Services.GetRequiredService<ToastService>().Mensajes.Should().Contain(m => m.Mensaje == "1 empresa(s) restaurada(s).");
    }

    // --- Empresa gestionada activa (lote 3 del selector de Tenant beneficiario) ----------------

    private static readonly Guid Origen = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid EmpresaNorte = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
    private static readonly Guid EmpresaSur = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000003");

    private static MediatorFalso ConCartera(bool origenGestionado)
    {
        var mediador = new MediatorFalso { Almacen = { Empresa("Refrielectric S.A.") } };
        mediador.Autorizados.Clear();
        mediador.Autorizados.AddRange(
        [
            new ClienteAutorizadoDto(Origen, "Operador de prueba", EsOrigen: true, EsGestionadoPorOperacion: origenGestionado),
            new ClienteAutorizadoDto(EmpresaNorte, "Empresa Norte", EsOrigen: false, EsGestionadoPorOperacion: true),
            new ClienteAutorizadoDto(EmpresaSur, "Empresa Sur", EsOrigen: false, EsGestionadoPorOperacion: true),
        ]);
        return mediador;
    }

    /// <summary>
    /// Rediseño de listados, fase 1: la cabecera de una línea ya no repite qué empresa
    /// gestionada está activa —lo dice el selector de la barra lateral—, pero la lista sí es la
    /// de esa empresa.
    /// </summary>
    [Fact]
    public void Con_varias_empresas_gestionadas_la_lista_es_la_de_la_activa_sin_rotulo_en_la_cabecera()
    {
        Seleccion = new SeleccionEmpresaGestionadaDePrueba(EmpresaSur);

        var cut = Renderizar(ConCartera(origenGestionado: false));

        cut.FindAll(".cabecera-empresa-activa").Should().BeEmpty();
        cut.Find(".cabecera-pagina .cabecera-listado-contador").TextContent.Trim().Should().Be("1");
        cut.Markup.Should().Contain("Refrielectric S.A.");
    }

    [Fact]
    public void Un_usuario_mono_Tenant_no_ve_cabecera_de_empresa_gestionada()
    {
        var cut = Renderizar(new MediatorFalso { Almacen = { Empresa("Refrielectric S.A.") } });

        cut.FindAll(".cabecera-empresa-activa").Should().BeEmpty();
        cut.Markup.Should().Contain("Refrielectric S.A.");
    }

    [Fact]
    public void Sin_empresa_elegida_y_con_el_origen_sin_gestionar_pide_elegir_y_no_muestra_datos_del_origen()
    {
        var mediador = ConCartera(origenGestionado: false);

        var cut = Renderizar(mediador);

        cut.Markup.Should().Contain("Selecciona una empresa de tu cartera");
        cut.Markup.Should().NotContain("Refrielectric S.A.");
        cut.FindAll(".cabecera-empresa-activa").Should().BeEmpty("no hay empresa activa que nombrar en el estado 4a");
        cut.FindAll("header.cabecera-pagina a[data-keytip=X]").Should().BeEmpty("el icono exportaría datos del origen sin Empresa elegida");
        cut.FindAll(".cabecera-pagina .cabecera-listado-contador").Should().BeEmpty();
        ConsultasDeLista(mediador).Should().Be(0, "no se piden las empresas de la organización de origen");
    }

    [Fact]
    public void Con_el_origen_gestionado_y_sin_empresa_elegida_la_lista_es_la_del_origen()
    {
        var cut = Renderizar(ConCartera(origenGestionado: true));

        cut.Markup.Should().NotContain("Selecciona una empresa de tu cartera");
        cut.FindAll(".cabecera-empresa-activa").Should().BeEmpty();
        cut.Markup.Should().Contain("Refrielectric S.A.");
    }

    [Fact]
    public void Mientras_se_resuelve_la_empresa_activa_no_se_monta_la_lista_ni_se_ofrece_la_exportacion()
    {
        var mediador = ConCartera(origenGestionado: false);
        var puerta = new TaskCompletionSource();
        mediador.RetenerAutorizados = puerta.Task;

        Registrar(mediador);
        Services.GetRequiredService<NavigationManager>().NavigateTo("empresas");
        var cut = Render<Empresas>();
        cut.FindAll("header.cabecera-pagina a[data-keytip=X]").Should().BeEmpty("sin Empresa resuelta no se ofrece el enlace Exportar");
        ConsultasDeLista(mediador).Should().Be(0);

        puerta.SetResult();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Selecciona una empresa de tu cartera"));
        cut.FindAll("header.cabecera-pagina a[data-keytip=X]").Should().BeEmpty();
        ConsultasDeLista(mediador).Should().Be(0, "ni antes ni después de resolverse se pide la lista del origen");
    }

    [Fact]
    public void Con_el_contexto_resuelto_a_una_empresa_la_lista_se_monta_tras_la_carga()
    {
        Seleccion = new SeleccionEmpresaGestionadaDePrueba(EmpresaSur);
        var mediador = ConCartera(origenGestionado: false);
        var puerta = new TaskCompletionSource();
        mediador.RetenerAutorizados = puerta.Task;

        Registrar(mediador);
        Services.GetRequiredService<NavigationManager>().NavigateTo("empresas");
        var cut = Render<Empresas>();
        ConsultasDeLista(mediador).Should().Be(0);
        cut.Markup.Should().NotContain("Refrielectric S.A.");

        puerta.SetResult();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Refrielectric S.A."));
    }
}
