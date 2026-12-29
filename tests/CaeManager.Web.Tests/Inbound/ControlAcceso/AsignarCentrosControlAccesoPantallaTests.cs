using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using AngleSharp.Dom;
using Bunit;
using Bunit.TestDoubles;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Inbound.ControlAcceso.Commands.AsignarCentrosControlAcceso;
using CaeManager.Application.Inbound.ControlAcceso.Queries.ObtenerCentrosDeControlAccesoDeUsuario;
using CaeManager.Application.Inbound.ControlAcceso.Queries.ObtenerMisCentrosDeControlAcceso;
using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Application.Usuarios;
using CaeManager.Application.Usuarios.Queries.ObtenerCuentaUsuario;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using PaginaAsignar = CaeManager.Web.Features.Inbound.ControlAcceso.Pages.AsignarCentrosControlAcceso;

namespace CaeManager.Web.Tests.Inbound.ControlAcceso;

/// <summary>
/// AF-01: la pantalla con la que quien gestiona cuentas (Administrador o Dirección CAE del Tenant TCE) elige los Centros de
/// trabajo en cuya portería entra una persona con el rol «Control de acceso». Fija sus enlaces, rótulos, acciones y estados
/// (cargando, vacío, error de carga, error al guardar, guardando y éxito). Qué Centros son asignables lo decide
/// <see cref="AsignarCentrosControlAccesoCommand"/> (su propio test está en Application.Tests): aquí solo se comprueba lo que la
/// pantalla pinta y lo que manda. Los nombres de persona y de Centros son de prueba.
/// </summary>
public class AsignarCentrosControlAccesoPantallaTests : BunitContext
{
    private static readonly Guid UsuarioId = Guid.Parse("11111111-0000-0000-0000-000000000001");
    private static readonly Guid CentroZaragozaId = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
    private static readonly Guid CentroHuescaId = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
    private static readonly Guid CentroCalatayudId = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000003");

    private const string Persona = "Marta Ruiz Lacasta";
    private const string Zaragoza = "Planta Zaragoza Norte";
    private const string Huesca = "Almacén Huesca";
    private const string Calatayud = "Nave Calatayud";
    private const string ClienteDelta = "Logística Delta Sur S.A.";
    private const string ClienteArcos = "Frigoríficos Arcos S.A.";

    // La Empresa del Centro es otra persona jurídica que el Cliente empresarial: valores distintos para que el rótulo no pueda
    // pintar uno por el otro sin que el test lo note.
    private const string EmpresaZaragoza = "Instalaciones Ebro S.L.";
    private const string EmpresaHuesca = "Mantenimientos Pirineo S.L.";
    private const string EmpresaCalatayud = "Servicios Jalón S.L.";

    private const string MotivoSinCambios = "Marca o desmarca algún Centro";
    private const string MotivoCargando = "Cargando Centros…";
    private const string MensajeVacio = "No hay ningún Centro que se pueda asignar.";
    private const string MensajeCuentaNoValida = "Esta cuenta no tiene el rol Control de acceso.";
    private const string MensajeErrorCarga = "No pudimos cargar los Centros. Cierra y vuelve a abrir.";

    // Las pantallas cargan con awaits reales (el doble cede el hilo con Task.Yield).
    private static readonly TimeSpan Plazo = TimeSpan.FromSeconds(5);

    private readonly MediadorDePrueba _mediador = new();
    private readonly ToastService _toasts = new();

    public AsignarCentrosControlAccesoPantallaTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddSingleton<IMediator>(_mediador);
        Services.AddSingleton(_toasts);
        Services.AddLogging();
        Services.AddSingleton<CaeManager.Application.Common.IAlertaOperativa>(_alertas);
    }

    private readonly AlertasAnotadas _alertas = new();

    private sealed class AlertasAnotadas : CaeManager.Application.Common.IAlertaOperativa
    {
        public List<Exception> Capturadas { get; } = [];
        public void Emitir(string mensaje, CaeManager.Application.Common.NivelAlertaOperativa nivel) { }
        public void CapturarExcepcion(Exception excepcion) => Capturadas.Add(excepcion);
        public void DejarMigaDePan(string mensaje) { }
        public IDisposable IniciarAmbitoDeCaptura() => new Nada();
        private sealed class Nada : IDisposable { public void Dispose() { } }
    }

    private sealed class MediadorDePrueba : IMediator
    {
        public Result<CuentaUsuario> Cuenta { get; set; } = Result.Exito(CuentaConElRol(AutoridadSobreCuentas.RolControlAcceso));

        public IReadOnlyList<CentroSelectorDto> Centros { get; set; } =
        [
            new(CentroZaragozaId, Zaragoza, ClienteDelta, EmpresaZaragoza),
            new(CentroHuescaId, Huesca, ClienteArcos, EmpresaHuesca),
            new(CentroCalatayudId, Calatayud, ClienteDelta, EmpresaCalatayud),
        ];

        public IReadOnlyList<CentroDeControlAccesoDto> Asignados { get; set; } = [];
        public Result RespuestaGuardar { get; set; } = Result.Exito();

        /// <summary>Si se fija, esa petición lanza una excepción inesperada (la pantalla no puede dejar caer el circuito).</summary>
        public Type? FallaEn { get; set; }

        /// <summary>Lo que lanza <see cref="FallaEn"/>.</summary>
        public Exception Fallo { get; set; } = new InvalidOperationException("fallo de prueba");

        /// <summary>Si se fija, la lectura de Centros no responde hasta que se complete: para ver la pantalla cargando.</summary>
        public TaskCompletionSource? RetenerCentros { get; set; }

        public TaskCompletionSource? RetenerAsignadosDePrimeraCuenta { get; set; }

        /// <summary>Si se fija, la lectura de asignados de la primera cuenta, al soltarse, falla con una excepción que no es de
        /// cancelación (un error de base de datos que llega después de cambiar de cuenta).</summary>
        public bool AsignadosDePrimeraCuentaFallanAlSoltar { get; set; }

        /// <summary>Si se fija, la lectura de la primera cuenta no responde hasta que se complete, aunque se cancele.</summary>
        public TaskCompletionSource? RetenerCuentaDePrimeraCuenta { get; set; }

        /// <summary>Si se fija, el guardado no responde hasta que se complete: para ver la pantalla guardando.</summary>
        public TaskCompletionSource? RetenerGuardado { get; set; }

        /// <summary>Si se fija, el guardado retenido responde aunque la pantalla haya cancelado la petición (un servidor que ya la
        /// procesó): para ver qué hace la pantalla con una respuesta que llega después de cambiar de cuenta.</summary>
        public bool GuardadoIgnoraCancelacion { get; set; }

        public ListaSegura<object> Enviadas { get; } = [];
        public ListaSegura<(object Peticion, CancellationToken Token)> Tokens { get; } = [];

        // Una señal por tipo de petición, completada al registrarla (antes de retenerla o responderla). Los tests esperan la señal en
        // vez de apoyarse en un re-render de la pantalla: el doble registra tras ceder el hilo, y si el primer intento de una espera
        // por render precede al registro no hay otro render que la reevalúe.
        private readonly ConcurrentDictionary<Type, TaskCompletionSource> _entradas = new();

        private TaskCompletionSource Entrada(Type peticion) =>
            _entradas.GetOrAdd(peticion, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        /// <summary>Se completa cuando el doble ya ha registrado una petición de ese tipo (en Enviadas y en Tokens).</summary>
        public Task EntroAsync<TPeticion>() => Entrada(typeof(TPeticion)).Task.WaitAsync(Plazo);

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            // Respuestas capturadas antes de registrar la petición: el test puede cambiarlas en cuanto ve el registro.
            var cuentaLeida = Cuenta;
            var asignados = Asignados;
            Enviadas.Add(request);
            Tokens.Add((request, cancellationToken));
            Entrada(request.GetType()).TrySetResult();
            if (request.GetType() == FallaEn)
                throw Fallo;
            if (request is ObtenerCentrosParaGestionInboundQuery && RetenerCentros is { } carga)
                await carga.Task.WaitAsync(cancellationToken);
            if (request is AsignarCentrosControlAccesoCommand && RetenerGuardado is { } guardado)
                await (GuardadoIgnoraCancelacion ? guardado.Task : guardado.Task.WaitAsync(cancellationToken));

            object respuesta = request switch
            {
                ObtenerCuentaUsuarioQuery => cuentaLeida,
                ObtenerCentrosParaGestionInboundQuery => Centros,
                ObtenerCentrosDeControlAccesoDeUsuarioQuery => asignados,
                AsignarCentrosControlAccesoCommand => RespuestaGuardar,
                _ => throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}."),
            };
            // Conserva la respuesta original aunque la consulta ignore la cancelación al navegar.
            if (request is ObtenerCentrosDeControlAccesoDeUsuarioQuery consulta && consulta.UsuarioId == UsuarioId
                && RetenerAsignadosDePrimeraCuenta is { } espera)
            {
                await espera.Task;
                if (AsignadosDePrimeraCuentaFallanAlSoltar)
                    throw new InvalidOperationException("fallo tardío de prueba");
            }

            if (request is ObtenerCuentaUsuarioQuery lectura && lectura.UsuarioId == UsuarioId
                && RetenerCuentaDePrimeraCuenta is { } cuentaRetenida)
                await cuentaRetenida.Task;
            return (TResponse)respuesta;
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

    private static CuentaUsuario CuentaConElRol(string rol) =>
        new(UsuarioId, "marta.ruiz@example.test", Persona, true, [rol], false, true, false, Guid.NewGuid());

    private static string[] RolesDe(Type pagina) =>
        pagina.GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>()
            .SelectMany(a => (a.Roles ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .ToArray();

    private async Task<IRenderedComponent<PaginaAsignar>> AbrirAsync(bool esperarCarga = true)
    {
        var cut = Render<PaginaAsignar>(p => p.Add(c => c.UsuarioId, UsuarioId));
        if (esperarCarga)
            await cut.WaitForStateAsync(() => !cut.Markup.Contains("esqueleto-lista", StringComparison.Ordinal), Plazo);
        return cut;
    }

    private NavigationManager Navegacion => Services.GetRequiredService<NavigationManager>();

    private List<T> Enviadas<T>() => _mediador.Enviadas.OfType<T>().ToList();

    private static IElement Casilla(IRenderedComponent<PaginaAsignar> cut, string centro) =>
        cut.FindAll("label.campo-checkbox").Single(l => l.TextContent.Contains(centro, StringComparison.Ordinal)).QuerySelector("input")!;

    private static IReadOnlyList<IElement> Casillas(IRenderedComponent<PaginaAsignar> cut) =>
        [.. cut.FindAll("label.campo-checkbox input[type=checkbox]")];

    private static bool EstaMarcada(IRenderedComponent<PaginaAsignar> cut, string centro) => Casilla(cut, centro).HasAttribute("checked");

    private static IElement Guardar(IRenderedComponent<PaginaAsignar> cut) =>
        cut.Find(".modal-pie .boton-espera-fila > button:not(.boton-espera-cancelar)");

    private static IElement Cancelar(IRenderedComponent<PaginaAsignar> cut) => cut.Find(".modal-pie > button");

    private static string Titulo(IRenderedComponent<PaginaAsignar> cut) => cut.Find(".modal-header h2").TextContent.Trim();

    private static string? AlertaDelFormulario(IRenderedComponent<PaginaAsignar> cut) =>
        cut.FindAll(".modal-aviso .alerta-formulario").SingleOrDefault()?.TextContent.Trim();

    private static Task AlternarAsync(IRenderedComponent<PaginaAsignar> cut, string centro, bool marcado) =>
        Casilla(cut, centro).ChangeAsync(new ChangeEventArgs { Value = marcado });

    private static Task PulsarAsync(IElement boton) => boton.ClickAsync(new MouseEventArgs());

    private static bool Pregunta(IRenderedComponent<PaginaAsignar> cut, string titulo) =>
        cut.FindAll("h2").Any(h => h.TextContent.Trim() == titulo);

    // ------------------------------------------------------------------ enlace y permisos

    [Fact]
    public void La_pantalla_cuelga_de_la_ruta_de_asignacion_con_el_identificador_de_la_cuenta()
    {
        typeof(PaginaAsignar).GetCustomAttributes<RouteAttribute>(true).Select(r => r.Template)
            .Should().Equal("/inbound/control-acceso/asignar/{UsuarioId:guid}");
    }

    [Fact]
    public void Solo_la_abren_quienes_gestionan_cuentas_Administrador_y_Direccion_CAE()
    {
        var pagina = typeof(PaginaAsignar);
        var admitidos = RolesDe(pagina);

        // Lista exacta, con los nombres literales: cambiar un rol (o añadir otro) rompe aquí aunque Roles y la autoridad sobre cuentas
        // se cambien a la vez.
        admitidos.Should().BeEquivalentTo(new[] { "Administrador", "DireccionCae" });
        admitidos.Should().BeEquivalentTo(new[] { Roles.Administrador, Roles.DireccionCae });
        admitidos.Should().BeEquivalentTo(AutoridadSobreCuentas.RolesQueGestionanCuentas,
            "la query de la cuenta exige la misma autoridad: pantalla y query dicen lo mismo");

        // Los metadatos que abrirían la pantalla a otros: un segundo Authorize (se suman como «y»), una política, o un AllowAnonymous
        // en la página o en la base de la que hereda.
        var autorizaciones = pagina.GetCustomAttributes<AuthorizeAttribute>(true).ToList();
        autorizaciones.Should().ContainSingle("un solo Authorize, el de los roles");
        autorizaciones.Single().Policy.Should().BeNullOrEmpty("la pantalla se rige por roles, no por una política que los sustituya");
        pagina.GetCustomAttributes<AllowAnonymousAttribute>(true).Should().BeEmpty("la pantalla de asignación no es pública");
    }

    // ------------------------------------------------------------------ cargando

    [Fact]
    public async Task Mientras_carga_ensena_el_esqueleto_y_Guardar_deshabilitado_con_su_motivo()
    {
        _mediador.RetenerCentros = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cut = await AbrirAsync(esperarCarga: false);

        await _mediador.EntroAsync<ObtenerCentrosParaGestionInboundQuery>();
        Enviadas<ObtenerCentrosParaGestionInboundQuery>().Should().ContainSingle();
        cut.FindAll(".esqueleto-lista").Should().ContainSingle();
        Casillas(cut).Should().BeEmpty();
        var guardar = Guardar(cut);
        guardar.HasAttribute("disabled").Should().BeTrue();
        guardar.GetAttribute("title").Should().Be(MotivoCargando);

        _mediador.RetenerCentros!.SetResult();
        await cut.WaitForStateAsync(() => !cut.Markup.Contains("esqueleto-lista", StringComparison.Ordinal), Plazo);
        Casillas(cut).Should().HaveCount(3, "al terminar de cargar, el esqueleto deja paso a los Centros");
    }

    [Fact]
    public async Task Pide_la_cuenta_los_Centros_asignables_y_los_ya_asignados_de_la_cuenta_que_se_abre()
    {
        await AbrirAsync();

        Enviadas<ObtenerCuentaUsuarioQuery>().Should().ContainSingle().Which.UsuarioId.Should().Be(UsuarioId);
        Enviadas<ObtenerCentrosDeControlAccesoDeUsuarioQuery>().Should().ContainSingle().Which.UsuarioId.Should().Be(UsuarioId);
        Enviadas<ObtenerCentrosParaGestionInboundQuery>().Should().ContainSingle();
        Enviadas<AsignarCentrosControlAccesoCommand>().Should().BeEmpty("abrir la pantalla no escribe nada");
    }

    // ------------------------------------------------------------------ lista de Centros

    [Fact]
    public async Task Ensena_el_nombre_de_la_persona_cada_Centro_con_su_Cliente_empresarial_y_las_dos_acciones()
    {
        var cut = await AbrirAsync();

        Titulo(cut).Should().Be($"Centros de {Persona}");
        var etiquetas = cut.FindAll("label.campo-checkbox");
        etiquetas.Should().HaveCount(3);
        etiquetas.Select(l => l.QuerySelector("small")!.TextContent.Trim())
            .Should().Equal([$"({ClienteDelta})", $"({ClienteArcos})", $"({ClienteDelta})"]);
        etiquetas.Select(l => l.TextContent).Should().Contain(t => t.Contains(Zaragoza, StringComparison.Ordinal))
            .And.Contain(t => t.Contains(Huesca, StringComparison.Ordinal))
            .And.Contain(t => t.Contains(Calatayud, StringComparison.Ordinal));
        cut.FindAll("label.campo-checkbox").Single(l => l.TextContent.Contains(Huesca, StringComparison.Ordinal))
            .QuerySelector("small")!.TextContent.Trim().Should().Be($"({ClienteArcos})");
        cut.FindAll("label.campo-checkbox").Single(l => l.TextContent.Contains(Zaragoza, StringComparison.Ordinal))
            .QuerySelector("small")!.TextContent.Trim().Should().Be($"({ClienteDelta})");
        // El rótulo es el del Cliente empresarial del Centro, no el de su Empresa (el doble les da valores distintos).
        cut.Markup.Should().NotContain(EmpresaZaragoza).And.NotContain(EmpresaHuesca).And.NotContain(EmpresaCalatayud);
        Cancelar(cut).TextContent.Trim().Should().Be("Cancelar");
        Guardar(cut).TextContent.Trim().Should().Be("Guardar");
        AlertaDelFormulario(cut).Should().BeNull("una carga correcta no enseña ningún error");
    }

    [Theory]
    [InlineData("es-ES", "Marca un Centro para conceder acceso a su portería o desmárcalo para retirarlo. Los cambios se aplican al guardar.")]
    [InlineData("ca-ES", "Marca un Centre per concedir accés a la seva porteria o desmarca'l per retirar-lo. Els canvis s'apliquen en desar.")]
    public async Task La_ayuda_explica_como_conceder_y_retirar_el_acceso_a_porteria(string cultura, string ayuda)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);
            var cut = await AbrirAsync();
            cut.Find("p.texto-ayuda-campo").TextContent.Trim().Should().Be(ayuda);
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public async Task Los_Centros_ya_asignados_vienen_marcados_y_el_resto_no()
    {
        _mediador.Asignados = [new CentroDeControlAccesoDto(CentroHuescaId, Huesca)];
        var cut = await AbrirAsync();

        EstaMarcada(cut, Huesca).Should().BeTrue();
        EstaMarcada(cut, Zaragoza).Should().BeFalse();
        EstaMarcada(cut, Calatayud).Should().BeFalse();
    }

    // ------------------------------------------------------------------ Guardar según haya cambios

    [Fact]
    public async Task Sin_cambios_Guardar_esta_deshabilitado_y_dice_por_que()
    {
        _mediador.Asignados = [new CentroDeControlAccesoDto(CentroHuescaId, Huesca)];
        var cut = await AbrirAsync();

        var guardar = Guardar(cut);
        guardar.HasAttribute("disabled").Should().BeTrue();
        guardar.GetAttribute("title").Should().Be(MotivoSinCambios);
    }

    [Fact]
    public async Task Marcar_un_Centro_habilita_Guardar_y_volver_a_lo_guardado_lo_deshabilita()
    {
        var cut = await AbrirAsync();

        await AlternarAsync(cut, Zaragoza, true);
        EstaMarcada(cut, Zaragoza).Should().BeTrue();
        Guardar(cut).HasAttribute("disabled").Should().BeFalse();
        Guardar(cut).GetAttribute("title").Should().BeNull("habilitado no lleva motivo");

        await AlternarAsync(cut, Zaragoza, false);
        EstaMarcada(cut, Zaragoza).Should().BeFalse();
        Guardar(cut).HasAttribute("disabled").Should().BeTrue("marcar y desmarcar el mismo Centro deja la lista como estaba guardada");
        Guardar(cut).GetAttribute("title").Should().Be(MotivoSinCambios);
    }

    // ------------------------------------------------------------------ guardar

    [Fact]
    public async Task El_Centro_sin_razon_social_visible_se_puede_asignar_sin_perder_los_ya_marcados()
    {
        _mediador.Centros =
        [
            new(CentroHuescaId, Huesca, string.Empty, string.Empty),
            new(CentroZaragozaId, Zaragoza, ClienteDelta, EmpresaZaragoza)
        ];
        _mediador.Asignados = [new CentroDeControlAccesoDto(CentroZaragozaId, Zaragoza)];
        var cut = await AbrirAsync();

        cut.FindAll("label.campo-checkbox").Single(l => l.TextContent.Contains(Huesca, StringComparison.Ordinal))
            .QuerySelector("small").Should().BeNull();
        await AlternarAsync(cut, Huesca, true);
        await PulsarAsync(Guardar(cut));

        var orden = Enviadas<AsignarCentrosControlAccesoCommand>().Should().ContainSingle().Which;
        orden.CentroIdsDePartida.Should().Equal(CentroZaragozaId);
        orden.CentroIds.Should().BeEquivalentTo([CentroZaragozaId, CentroHuescaId]);
    }

    [Fact]
    public async Task Guardar_manda_exactamente_los_Centros_marcados_de_esa_cuenta_y_avisa_con_un_toast_de_exito()
    {
        _mediador.Asignados = [new CentroDeControlAccesoDto(CentroZaragozaId, Zaragoza)];
        var cut = await AbrirAsync();

        await AlternarAsync(cut, Huesca, true);
        await AlternarAsync(cut, Zaragoza, false);
        await AlternarAsync(cut, Calatayud, true);
        await PulsarAsync(Guardar(cut));

        var orden = Enviadas<AsignarCentrosControlAccesoCommand>().Should().ContainSingle().Which;
        orden.UsuarioId.Should().Be(UsuarioId);
        orden.CentroIdsDePartida.Should().Equal(CentroZaragozaId);
        orden.CentroIds.Should().BeEquivalentTo(new[] { CentroHuescaId, CentroCalatayudId });
        var aviso = _toasts.Mensajes.Should().ContainSingle().Which;
        aviso.Mensaje.Should().Be($"Centros de {Persona} actualizados.");
        aviso.Tono.Should().Be(TonoToast.Exito);
        AlertaDelFormulario(cut).Should().BeNull();
    }

    [Fact]
    public async Task Solo_queda_un_Centro_de_baja_avisa_antes_de_retirar_y_no_permite_volver_a_marcarlo()
    {
        _mediador.Centros = [];
        _mediador.Asignados = [new(CentroHuescaId, Huesca) { SoloSalida = true, HayEntradasAbiertas = true }];
        var cut = await AbrirAsync();

        EstaMarcada(cut, Huesca).Should().BeTrue();
        cut.Find("label.campo-checkbox").TextContent.Should().Contain("De baja").And.Contain("Todavía hay personas dentro");
        Guardar(cut).HasAttribute("disabled").Should().BeTrue();
        await AlternarAsync(cut, Huesca, false);
        Casilla(cut, Huesca).HasAttribute("disabled").Should().BeTrue();
        EstaMarcada(cut, Huesca).Should().BeFalse();
        Guardar(cut).HasAttribute("disabled").Should().BeFalse();
        await PulsarAsync(Guardar(cut));

        var orden = Enviadas<AsignarCentrosControlAccesoCommand>().Should().ContainSingle().Which;
        orden.CentroIdsDePartida.Should().Equal(CentroHuescaId);
        orden.CentroIdsDeBajaDePartida.Should().Equal(CentroHuescaId);
        orden.CentroIds.Should().BeEmpty();
    }

    [Fact]
    public async Task La_baja_posterior_al_selector_aparece_una_sola_vez_y_se_conserva_al_marcar_otro_Centro()
    {
        _mediador.Asignados = [new(CentroHuescaId, Huesca) { SoloSalida = true }];
        var cut = await AbrirAsync();

        EstaMarcada(cut, Huesca).Should().BeTrue();
        cut.Find(".lista-seleccion-multiple").TextContent.Should().Contain("De baja").And.NotContain("Todavía hay personas dentro");
        await AlternarAsync(cut, Zaragoza, true);
        await PulsarAsync(Guardar(cut));

        var orden = Enviadas<AsignarCentrosControlAccesoCommand>().Should().ContainSingle().Which;
        orden.CentroIdsDeBajaDePartida.Should().Equal(CentroHuescaId);
        orden.CentroIds.Should().BeEquivalentTo([CentroHuescaId, CentroZaragozaId]);
    }

    [Fact]
    public async Task Desmarcar_todos_los_Centros_ya_asignados_es_un_cambio_y_guarda_la_lista_vacia()
    {
        _mediador.Asignados = [new CentroDeControlAccesoDto(CentroZaragozaId, Zaragoza)];
        var cut = await AbrirAsync();

        await AlternarAsync(cut, Zaragoza, false);
        Guardar(cut).HasAttribute("disabled").Should().BeFalse("quitar el último Centro también es un cambio que se puede guardar");
        await PulsarAsync(Guardar(cut));

        var orden = Enviadas<AsignarCentrosControlAccesoCommand>().Should().ContainSingle().Which;
        orden.CentroIdsDePartida.Should().Equal(CentroZaragozaId);
        orden.CentroIds.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_guardado_rechazado_ensena_su_mensaje_en_el_formulario_sin_toast_y_sin_cerrarlo()
    {
        _mediador.RespuestaGuardar = Result.Fallo(Error.Crear("ControlAcceso.CentroFueraDeAlcance", "No puedes asignar uno de esos Centros."));
        var cut = await AbrirAsync();

        await AlternarAsync(cut, Zaragoza, true);
        await PulsarAsync(Guardar(cut));

        AlertaDelFormulario(cut).Should().Be("No puedes asignar uno de esos Centros.");
        _toasts.Mensajes.Should().BeEmpty("un fallo del formulario se dice en el formulario, no con un aviso de éxito");
        cut.FindAll(".modal-contenido").Should().ContainSingle("el formulario sigue abierto");
        Navegacion.Uri.Should().NotEndWith("/usuarios");
        EstaMarcada(cut, Zaragoza).Should().BeTrue("lo marcado se conserva para corregirlo");
        Casillas(cut).Should().OnlyContain(c => !c.HasAttribute("disabled"));
        Guardar(cut).HasAttribute("disabled").Should().BeFalse("se puede reintentar");
    }

    [Fact]
    public async Task Un_fallo_inesperado_al_guardar_conserva_la_seleccion_y_dice_que_no_se_pudo_confirmar()
    {
        var cut = await AbrirAsync();
        await AlternarAsync(cut, Zaragoza, true);
        _mediador.FallaEn = typeof(AsignarCentrosControlAccesoCommand);

        await PulsarAsync(Guardar(cut));

        AlertaDelFormulario(cut).Should().StartWith("No pudimos confirmar si la asignación se ha guardado.");
        _toasts.Mensajes.Should().BeEmpty("no se da por guardado lo que no se ha confirmado");
        EstaMarcada(cut, Zaragoza).Should().BeTrue("la selección pendiente no se pierde");
        Guardar(cut).HasAttribute("disabled").Should().BeFalse("se puede reintentar");
        _alertas.Capturadas.Should().ContainSingle("el fallo queda registrado para diagnosticarlo");
    }

    /// <summary>Un tiempo de espera agotado también llega como cancelación, pero la pantalla sigue abierta.</summary>
    [Fact]
    public async Task Un_guardado_que_agota_el_tiempo_dice_que_no_se_pudo_confirmar()
    {
        var cut = await AbrirAsync();
        await AlternarAsync(cut, Zaragoza, true);
        _mediador.Fallo = new TaskCanceledException();
        _mediador.FallaEn = typeof(AsignarCentrosControlAccesoCommand);

        await PulsarAsync(Guardar(cut));

        AlertaDelFormulario(cut).Should().StartWith("No pudimos confirmar si la asignación se ha guardado.");
        EstaMarcada(cut, Zaragoza).Should().BeTrue();
        Guardar(cut).HasAttribute("disabled").Should().BeFalse("se puede reintentar");
    }

    [Fact]
    public async Task Una_lectura_que_agota_el_tiempo_dice_que_no_pudo_cargar()
    {
        _mediador.Fallo = new TaskCanceledException();
        _mediador.FallaEn = typeof(ObtenerCentrosParaGestionInboundQuery);

        var cut = await AbrirAsync();

        AlertaDelFormulario(cut).Should().Be(MensajeErrorCarga);
        Guardar(cut).HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public async Task Tocar_una_casilla_tras_un_guardado_rechazado_quita_el_mensaje()
    {
        _mediador.RespuestaGuardar = Result.Fallo(Error.Crear("ControlAcceso.CentroFueraDeAlcance", "No puedes asignar uno de esos Centros."));
        var cut = await AbrirAsync();
        await AlternarAsync(cut, Zaragoza, true);
        await PulsarAsync(Guardar(cut));
        AlertaDelFormulario(cut).Should().NotBeNull();

        await AlternarAsync(cut, Huesca, true);

        AlertaDelFormulario(cut).Should().BeNull("quien corrige la lista deja de ver el error anterior");
    }

    [Fact]
    public async Task Mientras_guarda_bloquea_las_casillas_y_los_botones_y_manda_una_sola_orden()
    {
        _mediador.RetenerGuardado = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.RespuestaGuardar = Result.Fallo(Error.Crear("ControlAcceso.Otro", "No se pudo guardar."));
        var cut = await AbrirAsync();
        await AlternarAsync(cut, Zaragoza, true);

        var primerClic = PulsarAsync(Guardar(cut));
        await _mediador.EntroAsync<AsignarCentrosControlAccesoCommand>();

        Enviadas<AsignarCentrosControlAccesoCommand>().Should().ContainSingle();
        Casillas(cut).Should().OnlyContain(c => c.HasAttribute("disabled"), "no se cambia la lista mientras se guarda");
        Cancelar(cut).HasAttribute("disabled").Should().BeTrue("no se sale a mitad de un guardado");
        Guardar(cut).HasAttribute("disabled").Should().BeTrue("sin doble envío");

        // Segundo evento con el primero aún en vuelo: el clic sobre el botón ya deshabilitado y la orden de guardar entregada a la
        // pantalla sin pasar por el botón (un navegador que le quitó el `disabled`). Esta última cae sobre la guarda de la pantalla:
        // sin ella, esperaría al guardado retenido y la espera agotaría el plazo.
        await PulsarAsync(Guardar(cut));
        await cut.InvokeAsync(() => cut.FindComponent<ModalFormulario>().Instance.OnGuardar.InvokeAsync()).WaitAsync(Plazo);

        _mediador.RetenerGuardado!.SetResult();
        await primerClic.WaitAsync(Plazo);
        await cut.WaitForAssertionAsync(() =>
        {
            AlertaDelFormulario(cut).Should().Be("No se pudo guardar.");
            Casillas(cut).Should().OnlyContain(c => !c.HasAttribute("disabled"), "al terminar se puede volver a editar");
        }, Plazo);
        Enviadas<AsignarCentrosControlAccesoCommand>().Should().ContainSingle();
    }

    // Mutación: inicializar una sola vez y reutilizar el nombre y las casillas al cambiar la ruta.
    [Fact]
    public async Task Navegar_entre_cuentas_por_la_ruta_de_asignacion_sustituye_la_seleccion()
    {
        Navegacion.NavigateTo($"/inbound/control-acceso/asignar/{UsuarioId}");
        RenderFragment<RouteData> mostrar = datos => b =>
        {
            b.OpenComponent<RouteView>(0);
            b.AddComponentParameter(1, nameof(RouteView.RouteData), datos);
            b.CloseComponent();
        };
        _mediador.Asignados = [new(CentroZaragozaId, Zaragoza)];
        var rutas = Render<Router>(p => p.Add(r => r.AppAssembly, typeof(PaginaAsignar).Assembly).Add(r => r.Found, mostrar));
        var cut = rutas.FindComponent<PaginaAsignar>();
        await cut.WaitForStateAsync(() => Casillas(cut).Count == 3, Plazo);
        EstaMarcada(cut, Zaragoza).Should().BeTrue();

        var otra = PrepararSegundaCuenta();
        _mediador.RetenerCentros = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await rutas.InvokeAsync(() => Navegacion.NavigateTo($"/inbound/control-acceso/asignar/{otra}"));
        await cut.WaitForStateAsync(() => cut.Instance.UsuarioId == otra, Plazo);
        Casillas(cut).Should().BeEmpty();
        Titulo(cut).Should().NotContain(Persona);
        Guardar(cut).HasAttribute("disabled").Should().BeTrue();
        _mediador.RetenerCentros.SetResult();
        await cut.WaitForStateAsync(() => Casillas(cut).Count == 3, Plazo);
        Titulo(cut).Should().Contain("Lucía Vidal");
        EstaMarcada(cut, Zaragoza).Should().BeFalse();
        EstaMarcada(cut, Huesca).Should().BeTrue();
        Guardar(cut).HasAttribute("disabled").Should().BeTrue("la selección de partida solo contiene los Centros de la segunda cuenta");
        Enviadas<ObtenerCuentaUsuarioQuery>().Select(c => c.UsuarioId).Should().Equal(UsuarioId, otra);
        Enviadas<ObtenerCentrosDeControlAccesoDeUsuarioQuery>().Select(c => c.UsuarioId).Should().Equal(UsuarioId, otra);
    }

    private Guid PrepararSegundaCuenta()
    {
        var otra = Guid.NewGuid();
        _mediador.Cuenta = Result.Exito(_mediador.Cuenta.Valor with { Id = otra, NombreCompleto = "Lucía Vidal" });
        _mediador.Asignados = [new(CentroHuescaId, Huesca)];
        return otra;
    }

    // Mutación: publicar la última lectura que termina, aunque ya haya cambiado la cuenta.
    [Fact]
    public async Task La_respuesta_tardia_de_A_no_altera_el_nombre_ni_los_Centros_que_se_envian_para_B()
    {
        _mediador.Asignados = [new(CentroZaragozaId, Zaragoza)];
        _mediador.RetenerAsignadosDePrimeraCuenta = new();
        var cut = await AbrirAsync(esperarCarga: false);
        await _mediador.EntroAsync<ObtenerCentrosDeControlAccesoDeUsuarioQuery>();
        var otra = PrepararSegundaCuenta();
        cut.Render(p => p.Add(c => c.UsuarioId, otra));
        await cut.WaitForStateAsync(() => Casillas(cut).Count == 3, Plazo);
        await AlternarAsync(cut, Calatayud, true);
        var renders = cut.RenderCount;
        await cut.InvokeAsync(_mediador.RetenerAsignadosDePrimeraCuenta.SetResult);
        await cut.WaitForStateAsync(() => cut.RenderCount > renders, Plazo);

        Titulo(cut).Should().Contain("Lucía Vidal");
        EstaMarcada(cut, Zaragoza).Should().BeFalse();
        EstaMarcada(cut, Huesca).Should().BeTrue();
        EstaMarcada(cut, Calatayud).Should().BeTrue();
        await PulsarAsync(Guardar(cut));
        var orden = Enviadas<AsignarCentrosControlAccesoCommand>().Should().ContainSingle().Which;
        orden.UsuarioId.Should().Be(otra);
        orden.CentroIdsDePartida.Should().Equal(CentroHuescaId);
        orden.CentroIds.Should().BeEquivalentTo(new[] { CentroHuescaId, CentroCalatayudId });
    }

    // Mutación: publicar el resultado de un guardado de A que responde después de cambiar a B (aviso y cierre, o descarte de la
    // selección de B tras un conflicto que era de A).
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_guardado_tardio_de_A_no_avisa_ni_cierra_ni_descarta_la_seleccion_de_B(bool aceptado)
    {
        _mediador.RetenerGuardado = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.GuardadoIgnoraCancelacion = true;
        _mediador.RespuestaGuardar = aceptado ? Result.Exito() : Result.Fallo(ControlAccesoErrores.CambioConcurrente);
        var cut = await AbrirAsync();
        await AlternarAsync(cut, Zaragoza, true);
        var guardadoDeA = PulsarAsync(Guardar(cut));
        await _mediador.EntroAsync<AsignarCentrosControlAccesoCommand>();

        var otra = PrepararSegundaCuenta();
        cut.Render(p => p.Add(c => c.UsuarioId, otra));
        await cut.WaitForStateAsync(() => Casillas(cut).Count == 3, Plazo);
        var direccion = Navegacion.Uri;
        await cut.InvokeAsync(_mediador.RetenerGuardado.SetResult);
        await guardadoDeA.WaitAsync(Plazo);

        _toasts.Mensajes.Should().BeEmpty();
        Navegacion.Uri.Should().Be(direccion);
        AlertaDelFormulario(cut).Should().BeNull();
        Titulo(cut).Should().Contain("Lucía Vidal");
        Casillas(cut).Should().HaveCount(3).And.OnlyContain(c => !c.HasAttribute("disabled"));
        EstaMarcada(cut, Huesca).Should().BeTrue();
        EstaMarcada(cut, Zaragoza).Should().BeFalse();
        Enviadas<AsignarCentrosControlAccesoCommand>().Should().ContainSingle().Which.UsuarioId.Should().Be(UsuarioId);
    }

    // Mutación: dejar que la lectura tardía de A (que no atendió la cancelación) dé por terminada la carga de B, que sigue en vuelo.
    [Fact]
    public async Task La_lectura_tardia_de_A_no_da_por_cargada_la_de_B()
    {
        _mediador.Asignados = [new(CentroZaragozaId, Zaragoza)];
        _mediador.RetenerAsignadosDePrimeraCuenta = new();
        var cut = await AbrirAsync(esperarCarga: false);
        await _mediador.EntroAsync<ObtenerCentrosDeControlAccesoDeUsuarioQuery>();

        _mediador.RetenerCentros = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var otra = PrepararSegundaCuenta();
        cut.Render(p => p.Add(c => c.UsuarioId, otra));
        await EsperarRegistroAsync(() => Enviadas<ObtenerCentrosParaGestionInboundQuery>().Count == 2);
        var renders = cut.RenderCount;
        await cut.InvokeAsync(_mediador.RetenerAsignadosDePrimeraCuenta.SetResult);
        await cut.WaitForStateAsync(() => cut.RenderCount > renders, Plazo);

        cut.Markup.Should().Contain("esqueleto-lista", "la carga de B sigue en vuelo");
        Guardar(cut).HasAttribute("disabled").Should().BeTrue();
        _mediador.RetenerCentros.SetResult();
        await cut.WaitForStateAsync(() => Casillas(cut).Count == 3, Plazo);
        AlertaDelFormulario(cut).Should().BeNull();
        Titulo(cut).Should().Contain("Lucía Vidal");
        EstaMarcada(cut, Huesca).Should().BeTrue();
        EstaMarcada(cut, Zaragoza).Should().BeFalse("las asignaciones de A no entran en la selección de B");
    }

    // El registro de una petición en el doble no repinta la pantalla, así que se espera por sondeo con plazo y no por render.
    private static Task EsperarRegistroAsync(Func<bool> condicion) =>
        Task.Run(async () =>
        {
            while (!condicion())
                await Task.Delay(10);
        }).WaitAsync(Plazo);

    // Mutación: que el guardado de A, al responder tarde, dé por terminado el guardado de B, que sigue en vuelo.
    [Fact]
    public async Task El_guardado_tardio_de_A_no_desbloquea_el_guardado_en_vuelo_de_B()
    {
        var guardadoA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.RetenerGuardado = guardadoA;
        _mediador.GuardadoIgnoraCancelacion = true;
        _mediador.RespuestaGuardar = Result.Fallo(Error.Crear("ControlAcceso.Otro", "No se pudo guardar."));
        var cut = await AbrirAsync();
        await AlternarAsync(cut, Zaragoza, true);
        var guardadoDeA = PulsarAsync(Guardar(cut));
        await _mediador.EntroAsync<AsignarCentrosControlAccesoCommand>();

        var otra = PrepararSegundaCuenta();
        cut.Render(p => p.Add(c => c.UsuarioId, otra));
        await cut.WaitForStateAsync(() => Casillas(cut).Count == 3, Plazo);
        var guardadoB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.RetenerGuardado = guardadoB;
        await AlternarAsync(cut, Calatayud, true);
        var guardadoDeB = PulsarAsync(Guardar(cut));
        await EsperarRegistroAsync(() => Enviadas<AsignarCentrosControlAccesoCommand>().Count == 2);

        await cut.InvokeAsync(guardadoA.SetResult);
        await guardadoDeA.WaitAsync(Plazo);
        Casillas(cut).Should().OnlyContain(c => c.HasAttribute("disabled"), "el guardado de B sigue en vuelo");
        await cut.InvokeAsync(() => cut.FindComponent<ModalFormulario>().Instance.OnGuardar.InvokeAsync()).WaitAsync(Plazo);
        Enviadas<AsignarCentrosControlAccesoCommand>().Should().HaveCount(2, "sin una segunda orden de B mientras la primera sigue en vuelo");

        await cut.InvokeAsync(guardadoB.SetResult);
        await guardadoDeB.WaitAsync(Plazo);
        Enviadas<AsignarCentrosControlAccesoCommand>().Select(o => o.UsuarioId).Should().Equal(UsuarioId, otra);
    }

    // Mutación: publicar en B la cuenta A, leída tarde (su nombre en el título, o seguir leyendo sus Centros).
    [Fact]
    public async Task La_cuenta_leida_tarde_de_A_no_cambia_el_titulo_de_B_ni_sigue_leyendo()
    {
        _mediador.RetenerCuentaDePrimeraCuenta = new();
        var cut = await AbrirAsync(esperarCarga: false);
        await _mediador.EntroAsync<ObtenerCuentaUsuarioQuery>();

        var otra = PrepararSegundaCuenta();
        cut.Render(p => p.Add(c => c.UsuarioId, otra));
        await cut.WaitForStateAsync(() => Casillas(cut).Count == 3, Plazo);
        var renders = cut.RenderCount;
        await cut.InvokeAsync(_mediador.RetenerCuentaDePrimeraCuenta.SetResult);
        await cut.WaitForStateAsync(() => cut.RenderCount > renders, Plazo);

        Titulo(cut).Should().Contain("Lucía Vidal").And.NotContain(Persona);
        AlertaDelFormulario(cut).Should().BeNull();
        Enviadas<ObtenerCentrosParaGestionInboundQuery>().Should().ContainSingle("solo lee Centros la cuenta abierta");
        Enviadas<ObtenerCentrosDeControlAccesoDeUsuarioQuery>().Select(c => c.UsuarioId).Should().Equal(otra);
    }

    // Mutación: enseñar en B el error de una lectura de A que falla después de cambiar de cuenta.
    [Fact]
    public async Task Un_fallo_tardio_de_la_lectura_de_A_no_ensena_error_en_B()
    {
        _mediador.RetenerAsignadosDePrimeraCuenta = new();
        _mediador.AsignadosDePrimeraCuentaFallanAlSoltar = true;
        var cut = await AbrirAsync(esperarCarga: false);
        await _mediador.EntroAsync<ObtenerCentrosDeControlAccesoDeUsuarioQuery>();

        var otra = PrepararSegundaCuenta();
        cut.Render(p => p.Add(c => c.UsuarioId, otra));
        await cut.WaitForStateAsync(() => Casillas(cut).Count == 3, Plazo);
        var renders = cut.RenderCount;
        await cut.InvokeAsync(_mediador.RetenerAsignadosDePrimeraCuenta.SetResult);
        await cut.WaitForStateAsync(() => cut.RenderCount > renders, Plazo);

        AlertaDelFormulario(cut).Should().BeNull();
        Casillas(cut).Should().HaveCount(3).And.OnlyContain(c => !c.HasAttribute("disabled"));
        EstaMarcada(cut, Huesca).Should().BeTrue();
    }

    // Mutación: tratar CambioConcurrente como un error reintentable con la misma selección.
    [Fact]
    public async Task El_conflicto_impide_reenviar_y_al_reabrir_se_edita_sobre_las_asignaciones_vigentes()
    {
        _mediador.RespuestaGuardar = Result.Fallo(ControlAccesoErrores.CambioConcurrente);
        var cut = await AbrirAsync();
        await AlternarAsync(cut, Zaragoza, true);
        await PulsarAsync(Guardar(cut));
        AlertaDelFormulario(cut).Should().Be("Ha cambiado la asignación o el estado de algún Centro. Vuelve a abrir la pantalla y repite el cambio.");
        Casillas(cut).Should().BeEmpty();
        Guardar(cut).HasAttribute("disabled").Should().BeTrue();
        await cut.InvokeAsync(() => cut.FindComponent<ModalFormulario>().Instance.OnGuardar.InvokeAsync());
        Enviadas<AsignarCentrosControlAccesoCommand>().Should().ContainSingle();
        await PulsarAsync(Cancelar(cut));

        _mediador.Asignados = [new(CentroHuescaId, Huesca)];
        _mediador.RespuestaGuardar = Result.Exito();
        var reabierta = await AbrirAsync();
        Enviadas<ObtenerCentrosDeControlAccesoDeUsuarioQuery>().Should().HaveCount(2);
        EstaMarcada(reabierta, Zaragoza).Should().BeFalse();
        EstaMarcada(reabierta, Huesca).Should().BeTrue();
        Guardar(reabierta).HasAttribute("disabled").Should().BeTrue();
        await AlternarAsync(reabierta, Calatayud, true);
        await PulsarAsync(Guardar(reabierta));
        var ordenes = Enviadas<AsignarCentrosControlAccesoCommand>();
        ordenes.Should().HaveCount(2);
        ordenes[0].CentroIdsDePartida.Should().BeEmpty();
        ordenes[1].CentroIdsDePartida.Should().Equal(CentroHuescaId);
        ordenes[1].CentroIds.Should().BeEquivalentTo(new[] { CentroHuescaId, CentroCalatayudId });
    }

    // Mutación: comprobar solo el rol de la cuenta al entrar por enlace directo.
    [Fact]
    public async Task Una_cuenta_desactivada_con_el_rol_no_permite_leer_ni_asignar_Centros_por_enlace_directo()
    {
        _mediador.Cuenta = Result.Exito(_mediador.Cuenta.Valor with { Activa = false });
        var cut = await AbrirAsync();
        AlertaDelFormulario(cut).Should().Be("No disponible");
        Guardar(cut).HasAttribute("disabled").Should().BeTrue();
        await cut.InvokeAsync(() => cut.FindComponent<ModalFormulario>().Instance.OnGuardar.InvokeAsync());
        Enviadas<AsignarCentrosControlAccesoCommand>().Should().BeEmpty();
        Enviadas<ObtenerCentrosParaGestionInboundQuery>().Should().BeEmpty();
        Enviadas<ObtenerCentrosDeControlAccesoDeUsuarioQuery>().Should().BeEmpty();
    }

    // ------------------------------------------------------------------ sin Centros asignables

    [Fact]
    public async Task Sin_Centros_asignables_lo_dice_y_Guardar_queda_deshabilitado_con_ese_motivo()
    {
        _mediador.Centros = [];
        var cut = await AbrirAsync();

        cut.Find(".formulario-modal-contenido p").TextContent.Trim().Should().Be(MensajeVacio);
        Casillas(cut).Should().BeEmpty();
        var guardar = Guardar(cut);
        guardar.HasAttribute("disabled").Should().BeTrue();
        guardar.GetAttribute("title").Should().Be(MensajeVacio);
        AlertaDelFormulario(cut).Should().BeNull("no tener Centros que asignar no es un error");
        Cancelar(cut).HasAttribute("disabled").Should().BeFalse("se puede salir");
    }

    // ------------------------------------------------------------------ cuenta no válida y errores de carga

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_cuenta_sin_el_rol_Control_de_acceso_o_que_no_se_puede_leer_dice_que_no_es_valida_y_no_pide_Centros(bool consultaFalla)
    {
        _mediador.Cuenta = consultaFalla
            ? Result.Fallo<CuentaUsuario>(AutoridadSobreCuentas.NoEncontrado)
            : Result.Exito(CuentaConElRol(AutoridadSobreCuentas.RolGestorCae));
        var cut = await AbrirAsync();

        AlertaDelFormulario(cut).Should().Be(MensajeCuentaNoValida);
        Casillas(cut).Should().BeEmpty();
        cut.FindAll(".formulario-modal-contenido p").Should().BeEmpty("el error ocupa el sitio del estado vacío");
        Guardar(cut).HasAttribute("disabled").Should().BeTrue();
        Guardar(cut).GetAttribute("title").Should().Be(MensajeCuentaNoValida);
        Enviadas<ObtenerCentrosParaGestionInboundQuery>().Should().BeEmpty("no se leen Centros de una cuenta que no es de portería");
        Enviadas<ObtenerCentrosDeControlAccesoDeUsuarioQuery>().Should().BeEmpty();
    }

    [Theory]
    [InlineData(typeof(ObtenerCuentaUsuarioQuery))]
    [InlineData(typeof(ObtenerCentrosParaGestionInboundQuery))]
    [InlineData(typeof(ObtenerCentrosDeControlAccesoDeUsuarioQuery))]
    public async Task Si_falla_cualquiera_de_las_tres_lecturas_dice_que_no_pudo_cargar_y_no_deja_guardar(Type lecturaQueFalla)
    {
        _mediador.FallaEn = lecturaQueFalla;
        _mediador.Asignados = [new CentroDeControlAccesoDto(CentroZaragozaId, Zaragoza)];
        var cut = await AbrirAsync();

        AlertaDelFormulario(cut).Should().Be(MensajeErrorCarga);
        Casillas(cut).Should().BeEmpty("con una lectura a medias no se enseña una lista que, al guardarla, pisaría lo asignado");
        cut.FindAll(".formulario-modal-contenido p").Should().BeEmpty();
        Guardar(cut).HasAttribute("disabled").Should().BeTrue();
        Guardar(cut).GetAttribute("title").Should().Be(MensajeErrorCarga);
        Cancelar(cut).HasAttribute("disabled").Should().BeFalse("se puede cerrar y volver a abrir");
        Enviadas<AsignarCentrosControlAccesoCommand>().Should().BeEmpty();
    }

    // ------------------------------------------------------------------ salir

    [Fact]
    public async Task Cancelar_sin_cambios_vuelve_a_la_gestion_de_usuarios_sin_preguntar()
    {
        var cut = await AbrirAsync();

        await PulsarAsync(Cancelar(cut));

        Navegacion.Uri.Should().EndWith("/usuarios");
        Pregunta(cut, "¿Descartar cambios?").Should().BeFalse();
        cut.FindAll(".modal-contenido").Should().BeEmpty("la pantalla se cierra");
        Enviadas<AsignarCentrosControlAccesoCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Cancelar_con_cambios_pregunta_y_seguir_editando_conserva_lo_marcado()
    {
        var cut = await AbrirAsync();
        await AlternarAsync(cut, Zaragoza, true);

        await PulsarAsync(Cancelar(cut));

        Pregunta(cut, "¿Descartar cambios?").Should().BeTrue("Cancelar con una lista a medias pregunta como la X");
        Navegacion.Uri.Should().NotEndWith("/usuarios");
        await PulsarAsync(cut.FindAll("button").Single(b => b.TextContent.Trim() == "Seguir editando"));

        Pregunta(cut, "¿Descartar cambios?").Should().BeFalse();
        cut.FindAll(".modal-contenido").Should().ContainSingle();
        EstaMarcada(cut, Zaragoza).Should().BeTrue();
        Navegacion.Uri.Should().NotEndWith("/usuarios");
    }

    [Fact]
    public async Task Tras_guardar_con_exito_vuelve_a_la_gestion_de_usuarios_sin_preguntar_por_cambios()
    {
        var cut = await AbrirAsync();
        await AlternarAsync(cut, Huesca, true);

        await PulsarAsync(Guardar(cut));

        Enviadas<AsignarCentrosControlAccesoCommand>().Should().ContainSingle();
        Navegacion.Uri.Should().EndWith("/usuarios", "lo guardado ya no es un cambio que perder");
        cut.Markup.Should().NotContain("Salir y descartar");
        Pregunta(cut, "¿Descartar cambios?").Should().BeFalse();
    }

    [Fact]
    public async Task Cancelar_con_cambios_y_descartar_vuelve_a_la_gestion_de_usuarios_sin_preguntar_otra_vez()
    {
        var cut = await AbrirAsync();
        await AlternarAsync(cut, Zaragoza, true);
        await PulsarAsync(Cancelar(cut));
        Pregunta(cut, "¿Descartar cambios?").Should().BeTrue();

        await PulsarAsync(cut.FindAll("button").Single(b => b.TextContent.Trim() == "Descartar cambios"));

        Navegacion.Uri.Should().EndWith("/usuarios", "descartar es salir, no volver a preguntar");
        cut.Markup.Should().NotContain("Salir y descartar");
        Enviadas<AsignarCentrosControlAccesoCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Salir_por_la_aplicacion_con_Centros_sin_guardar_pregunta()
    {
        var cut = await AbrirAsync();
        await AlternarAsync(cut, Huesca, true);

        await cut.SalirYComprobarQuePreguntaAsync(Navegacion);
    }

    [Fact]
    public async Task Salir_por_la_aplicacion_con_cambios_y_confirmar_Salir_y_descartar_va_al_destino_sin_pasar_por_la_gestion_de_usuarios()
    {
        var cut = await AbrirAsync();
        await AlternarAsync(cut, Huesca, true);
        await cut.SalirYComprobarQuePreguntaAsync(Navegacion);

        await cut.PulsarEnElAvisoAsync("Salir y descartar");

        Navegacion.Uri.Should().EndWith(AvisoCambiosSinGuardarPrueba.DestinoFuera);
        var llegadas = ((BunitNavigationManager)Navegacion).History.Where(h => h.State == NavigationState.Succeeded)
            .Select(h => h.Uri).ToList();
        llegadas.Should().ContainSingle("solo el aviso navega: una sola llegada, la del destino que se quiso")
            .Which.Should().EndWith(AvisoCambiosSinGuardarPrueba.DestinoFuera);
        llegadas.Should().NotContain(u => u.EndsWith("/usuarios", StringComparison.Ordinal),
            "cerrar la pantalla por el aviso no pasa antes por la ruta de vuelta de «Cancelar»");
        cut.FindAll(".modal-contenido").Should().BeEmpty("la pantalla queda cerrada");
        cut.Markup.Should().NotContain("Salir y descartar", "descartar no vuelve a preguntar");
        Enviadas<AsignarCentrosControlAccesoCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Salir_por_la_aplicacion_sin_cambios_no_pregunta()
    {
        _mediador.Asignados = [new CentroDeControlAccesoDto(CentroHuescaId, Huesca)];
        var cut = await AbrirAsync();

        await cut.SalirYComprobarQueNoPreguntaAsync(Navegacion, "sin cambios no hay nada que perder");
    }

    // ------------------------------------------------------------------ al cerrarse la pantalla

    [Fact]
    public async Task Al_cerrarse_la_pantalla_cancela_las_lecturas_en_vuelo_sin_ensenar_un_error()
    {
        _mediador.RetenerCentros = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cut = await AbrirAsync(esperarCarga: false);
        await _mediador.EntroAsync<ObtenerCentrosParaGestionInboundQuery>();
        var token = _mediador.Tokens.Single(t => t.Peticion is ObtenerCentrosParaGestionInboundQuery).Token;
        token.IsCancellationRequested.Should().BeFalse("la pantalla sigue abierta");

        await CierreDePagina.CerrarPaginaAsync(cut, this);

        token.IsCancellationRequested.Should().BeTrue("una pantalla que ya no está no deja consultas sin dueño");
        _toasts.Mensajes.Should().BeEmpty();
    }
}
