using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Domain.Documentos;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Layout;
using CaeManager.Web.Features.Inbound;
using CaeManager.Web.Features.Inbound.Inicio.Components;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using CaeManager.Web.Features.Inbound.Validacion;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace CaeManager.Web.Tests;

public partial class InicioGen2Tests
{
    [Theory]
    [InlineData("es-ES", PapelActivo.Inbound, "Tu trabajo de hoy", "Ver documentos por validar", "Empezar a validar")]
    [InlineData("ca-ES", PapelActivo.TenantDeOrigen, "La teva feina d’avui", "Veure documents per validar", "Començar a validar")]
    public void El_Gestor_CAE_del_Tenant_TCE_abre_el_primer_documento_solo_al_pulsar(
        string cultura, PapelActivo papel, string titulo, string porValidar, string empezar)
    {
        var mediador = PrepararInicioInbound(papel: papel);
        var primero = DocumentoPendiente("Acreditación");
        var segundo = DocumentoPendiente("Formación");
        mediador.ColaInbound.AddRange([segundo, primero]);

        var cut = Renderizar(mediador, cultura: cultura);

        var bloque = cut.FindComponent<TrabajoDeHoy>();
        cut.FindAll(".contenedor-pagina > .cabecera-pagina + .tarjeta a[href='/inbound/validacion']").Should().ContainSingle();
        cut.FindAll(".contenedor-pagina .contenedor-pagina").Should().BeEmpty();
        bloque.Find("h2").TextContent.Should().Be(titulo);
        bloque.Find("a[href='/inbound/validacion']").TextContent.Trim().Should().Be(porValidar);
        bloque.Find("button").TextContent.Trim().Should().Be(empezar);
        bloque.Find("[role=status]").TextContent.Should().BeEmpty();
        mediador.OperacionesValidacion.Should().BeEmpty();

        bloque.Find("button").Click();

        mediador.OperacionesValidacion.Should().Equal(typeof(MaterializarVeredictosInboundCommand), typeof(ObtenerColaValidacionInboundQuery));
        Services.GetRequiredService<ColaEnCursoValidacion>().Ids.Should().Equal(IdFila(primero), IdFila(segundo));
        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith($"/inbound/validacion/{IdFila(primero)}");
    }

    [Theory]
    [InlineData(false, true, Roles.GestorCae, PapelActivo.Inbound)]
    [InlineData(true, false, Roles.GestorCae, PapelActivo.Inbound)]
    [InlineData(true, true, Roles.Consulta, PapelActivo.Inbound)]
    [InlineData(true, true, Roles.GestorCae, PapelActivo.Outbound)]
    [InlineData(true, true, Roles.GestorCae, PapelActivo.OperacionQueYaNoAutoriza)]
    public void Sin_linea_validacion_habilitada_o_capacidad_no_hay_accesos_ni_lecturas(
        bool vigente, bool habilitada, string rol, PapelActivo papel)
    {
        var mediador = PrepararInicioInbound(rol, papel, new LineaDePrueba { Vigente = vigente }, habilitada);

        var cut = Renderizar(mediador, rol: rol);

        cut.FindComponent<TrabajoDeHoy>().Markup.Trim().Should().BeEmpty();
        mediador.OperacionesValidacion.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void El_aviso_del_Tenant_TEC_se_conserva_y_solo_hay_bloque_si_tambien_es_Tenant_TCE(bool vigente)
    {
        var mediador = PrepararInicioInbound(Roles.Administrador, PapelActivo.TenantDeOrigen,
            new LineaDePrueba { Vigente = vigente }, aviso: true);

        var cut = Renderizar(mediador, rol: Roles.Administrador);

        DialogosDelAviso(cut).Should().ContainSingle();
        cut.FindComponent<TrabajoDeHoy>().FindAll("button").Should().HaveCount(vigente ? 1 : 0);
        mediador.OperacionesValidacion.Should().BeEmpty();
    }

    [Fact]
    public void Un_fallo_del_bloque_deja_visibles_el_Inicio_y_el_aviso()
    {
        var mediador = PrepararInicioInbound(Roles.Administrador, PapelActivo.TenantDeOrigen,
            new LineaDePrueba { Falla = true }, aviso: true);

        var cut = Renderizar(mediador, rol: Roles.Administrador);

        cut.WaitForAssertion(() => cut.FindAll("[data-limite-errores]").Should().ContainSingle());
        cut.FindAll(".dashboard-resumen").Should().NotBeEmpty();
        DialogosDelAviso(cut).Should().ContainSingle();
        mediador.OperacionesValidacion.Should().BeEmpty();
    }

    [Fact]
    public void Si_la_linea_caduca_antes_del_clic_no_se_materializa_ni_se_consulta()
    {
        var linea = new LineaDePrueba();
        var mediador = PrepararInicioInbound(linea: linea);
        var bloque = Renderizar(mediador).FindComponent<TrabajoDeHoy>();

        linea.Vigente = false;
        bloque.Find("button").Click();

        bloque.FindAll("button").Should().BeEmpty();
        mediador.OperacionesValidacion.Should().BeEmpty();
    }

    [Fact]
    public async Task Dos_clics_con_la_cola_pendiente_solo_materializan_y_consultan_una_vez()
    {
        var mediador = PrepararInicioInbound();
        var pendiente = new TaskCompletionSource<IReadOnlyList<DocumentoPendienteInboundDto>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        mediador.RespuestaColaInbound = pendiente.Task;
        var bloque = Renderizar(mediador).FindComponent<TrabajoDeHoy>();
        var empezar = bloque.FindComponents<Boton>().Single(b => b.Instance.OnClick.HasDelegate).Instance.OnClick;

        var primero = bloque.Find("button").ClickAsync(new MouseEventArgs());
        bloque.WaitForAssertion(() => bloque.Find("button").HasAttribute("disabled").Should().BeTrue());
        // El segundo clic ya salió del navegador antes de que se deshabilitara el botón.
        await bloque.InvokeAsync(() => empezar.InvokeAsync()).WaitAsync(TimeSpan.FromSeconds(10));
        mediador.OperacionesValidacion.Should().Equal(typeof(MaterializarVeredictosInboundCommand), typeof(ObtenerColaValidacionInboundQuery));
        NavegacionesDeInicio.Should().Be(0);

        var documento = DocumentoPendiente("Formación");
        pendiente.SetResult([documento]);
        await primero;

        NavegacionesDeInicio.Should().Be(1);
        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith($"/inbound/validacion/{IdFila(documento)}");
    }

    [Fact]
    public async Task Salir_durante_la_carga_cancela_la_consulta_y_descarta_la_respuesta_tardia()
    {
        var mediador = PrepararInicioInbound();
        var pendiente = new TaskCompletionSource<IReadOnlyList<DocumentoPendienteInboundDto>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        mediador.RespuestaColaInbound = pendiente.Task;
        var cut = Renderizar(mediador);
        var bloque = cut.FindComponent<TrabajoDeHoy>();
        var navegacion = Services.GetRequiredService<NavigationManager>();
        var cola = Services.GetRequiredService<ColaEnCursoValidacion>();

        var clic = bloque.Find("button").ClickAsync(new MouseEventArgs());
        bloque.WaitForAssertion(() => mediador.TokenColaInbound.CanBeCanceled.Should().BeTrue());
        await CierreDePagina.CerrarPaginaAsync(cut, this);
        mediador.TokenColaInbound.IsCancellationRequested.Should().BeTrue();
        pendiente.SetResult([DocumentoPendiente("Formación")]);
        await clic;

        cola.Ids.Should().BeEmpty();
        navegacion.Uri.Should().Be(navegacion.BaseUri);
        Renderer.UnhandledException.IsCompleted.Should().BeFalse();
    }

    [Theory]
    [InlineData("es-ES", "No se pudo cargar la cola")]
    [InlineData("ca-ES", "No s'ha pogut carregar la cua")]
    public void Un_fallo_al_pulsar_se_anuncia_en_el_bloque_y_permite_reintentar(
        string cultura, string mensaje)
    {
        var mediador = PrepararInicioInbound();
        var registro = new RegistroQueCapturaTodo<TrabajoDeHoy>();
        Services.AddSingleton<ILogger<TrabajoDeHoy>>(registro);
        var causa = new PostgresException("persona@ejemplo.test", "ERROR", "ERROR", "57014");
        var error = new InvalidOperationException("otra@ejemplo.test", causa);
        mediador.RespuestaColaInbound = Task.FromException<IReadOnlyList<DocumentoPendienteInboundDto>>(error);
        var cut = Renderizar(mediador, cultura: cultura);
        var bloque = cut.FindComponent<TrabajoDeHoy>();

        bloque.Find("button").Click();

        var diagnostico = DiagnosticoExcepcion.Describir(error);
        registro.DebeEstarLimpioDeDatosPersonales(error.Message, causa.MessageText);
        var entrada = registro.Entradas.Should().ContainSingle().Which;
        entrada.Nivel.Should().Be(LogLevel.Error);
        entrada.Contenido.Should().Contain(diagnostico);
        var alerta = Services.GetRequiredService<IAlertaOperativa>().Should().BeOfType<AlertaMudaDeInicio>().Which;
        var captura = alerta.CapturadasSinMensaje.Should().ContainSingle().Which;
        captura.Codigo.Should().Be("Inbound.Inicio.ColaNoAbierta");
        captura.Excepcion.Should().BeSameAs(error);
        captura.Excepcion.StackTrace.Should().NotBeNullOrEmpty();
        alerta.Capturadas.Should().BeEmpty();
        alerta.Mensajes.Should().BeEmpty();
        cut.FindAll("[data-limite-errores]").Should().BeEmpty();
        bloque.Find("[role=status]").TextContent.Should().Be(mensaje);
        bloque.Find("button").HasAttribute("disabled").Should().BeFalse();
        NavegacionesDeInicio.Should().Be(0);
        Services.GetRequiredService<ColaEnCursoValidacion>().Ids.Should().BeEmpty();

        mediador.RespuestaColaInbound = null;
        var documento = DocumentoPendiente("Formación");
        mediador.ColaInbound.Add(documento);
        bloque.Find("button").Click();

        bloque.Find("[role=status]").TextContent.Should().BeEmpty();
        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith($"/inbound/validacion/{IdFila(documento)}");
    }

    [Fact]
    public void Una_cancelacion_interna_con_el_Inicio_abierto_anuncia_el_fallo_y_permite_reintentar()
    {
        var mediador = PrepararInicioInbound();
        mediador.RespuestaColaInbound = Task.FromCanceled<IReadOnlyList<DocumentoPendienteInboundDto>>(
            new CancellationToken(canceled: true));
        var bloque = Renderizar(mediador).FindComponent<TrabajoDeHoy>();

        bloque.Find("button").Click();

        mediador.TokenColaInbound.IsCancellationRequested.Should().BeFalse();
        bloque.Find("[role=status]").TextContent.Should().Be("No se pudo cargar la cola");
        bloque.Find("button").HasAttribute("disabled").Should().BeFalse();
        NavegacionesDeInicio.Should().Be(0);
    }

    [Fact]
    public void Una_cola_no_disponible_se_distingue_de_una_cola_vacia()
    {
        var mediador = PrepararInicioInbound();
        Services.AddScoped<IServicioValidacionInbound>(servicios =>
            ActivatorUtilities.CreateInstance<ServicioValidacionInboundConBackend>(servicios,
                Options.Create(new OpcionesValidacionInbound { Habilitado = false })));
        var bloque = Renderizar(mediador).FindComponent<TrabajoDeHoy>();

        bloque.Find("button").Click();

        bloque.Find("[role=status]").TextContent.Should().Be("La cola de validación no está disponible");
        bloque.Find("button").HasAttribute("disabled").Should().BeFalse();
        NavegacionesDeInicio.Should().Be(0);
        mediador.OperacionesValidacion.Should().BeEmpty();
        Services.GetRequiredService<ColaEnCursoValidacion>().Ids.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Si_se_pierde_la_capacidad_o_se_apaga_la_opcion_antes_del_clic_no_se_lee_la_cola(bool pierdeCapacidad)
    {
        var mediador = PrepararInicioInbound();
        var usuario = new UsuarioInbound(Roles.GestorCae, PapelActivo.Inbound);
        Services.AddSingleton<IAutorizacionInbound>(new AutorizacionInbound(usuario));
        var bloque = Renderizar(mediador).FindComponent<TrabajoDeHoy>();

        if (pierdeCapacidad)
            usuario.RolEfectivo = Roles.Consulta;
        else
            Services.GetRequiredService<IOptions<OpcionesValidacionInbound>>().Value.Habilitado = false;
        bloque.Find("button").Click();

        bloque.Markup.Trim().Should().BeEmpty();
        mediador.OperacionesValidacion.Should().BeEmpty();
    }

    [Fact]
    public void Solo_se_anuncia_la_cola_vacia_tras_comprobarla_y_se_puede_volver_a_abrir()
    {
        var mediador = PrepararInicioInbound();
        var bloque = Renderizar(mediador).FindComponent<TrabajoDeHoy>();
        bloque.Find("[role=status]").TextContent.Should().BeEmpty();

        bloque.Find("button").Click();

        bloque.Find("[role=status]").TextContent.Should().Be("No te queda nada por validar");
        bloque.Find("button").HasAttribute("disabled").Should().BeFalse();
        Services.GetRequiredService<NavigationManager>().Uri.Should().Be(Services.GetRequiredService<NavigationManager>().BaseUri);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Sin_cartera_el_aviso_solo_sale_a_quien_no_tiene_trabajo_de_validacion(bool habilitada, bool saleElAviso)
    {
        var mediador = PrepararInicioInbound(habilitada: habilitada, sinCartera: true);

        var cut = Renderizar(mediador);

        cut.FindComponent<TrabajoDeHoy>().FindAll("button").Should().HaveCount(saleElAviso ? 0 : 1);
        cut.FindAll("[data-estado=sin-asignacion-cartera]").Should().HaveCount(saleElAviso ? 1 : 0);
        cut.FindAll(".dashboard-resumen").Should().BeEmpty("sin cartera no hay panel que resumir, con aviso o sin él");
    }

    [Theory]
    [InlineData(true, Roles.ControlAcceso, true)]
    [InlineData(false, Roles.ControlAcceso, false)]
    [InlineData(true, Roles.Consulta, false)]
    public void Quien_controla_la_entrada_llega_a_sus_Centros_y_no_lee_que_le_falta_cartera(bool vigente, string rol, bool esPorteria)
    {
        var mediador = PrepararInicioInbound(rol, linea: new LineaDePrueba { Vigente = vigente }, sinCartera: true);

        var cut = Renderizar(mediador, rol: rol);

        cut.FindAll("a[href='/inbound/control-acceso']").Select(a => a.TextContent.Trim())
            .Should().Equal(esPorteria ? ["Abrir mis Centros"] : Array.Empty<string>());
        cut.FindAll("[data-estado=sin-asignacion-cartera]").Should().HaveCount(esPorteria ? 0 : 1);
    }

    private MediadorDeInicio PrepararInicioInbound(string rol = Roles.GestorCae, PapelActivo papel = PapelActivo.Inbound,
        LineaDePrueba? linea = null, bool habilitada = true, bool aviso = false, bool sinCartera = false)
    {
        var kpis = sinCartera ? KpisACero() with { SinCarteraAsignada = true } : KpisACero() with { TrabajadoresActivos = 1 };
        var mediador = new MediadorDeInicio { Kpis = kpis };
        InboundServicios.Registrar(Services);
        Services.AddLogging();
        Services.AddSingleton<IAlertaOperativa>(new AlertaMudaDeInicio());
        Services.AddSingleton<IAvisoContratoTenantTec>(aviso ? new AvisosDePrueba(AvisoPendiente()) : new AvisosDePrueba());
        Services.AddSingleton<ILineaInboundVigente>(linea ?? new LineaDePrueba());
        Services.AddSingleton<IAutorizacionInbound>(new AutorizacionInbound(new UsuarioInbound(rol, papel)));
        Services.AddSingleton(Options.Create(new OpcionesValidacionInbound { Habilitado = habilitada }));
        Services.AddSingleton<ISender>(mediador);
        Services.AddScoped<IServicioValidacionInbound, ServicioValidacionInboundConBackend>();
        Services.AddSingleton<AperturasValidacionInbound>();
        Services.AddSingleton<ICurrentUserService>(new UsuarioInbound(rol, papel));
        Services.AddScoped<ColaEnCursoValidacion>();
        return mediador;
    }

    private static DocumentoPendienteInboundDto DocumentoPendiente(string requisito) =>
        new(Guid.NewGuid(), Guid.NewGuid(), requisito, Guid.NewGuid(), Guid.NewGuid(), "Ana Pérez", "12345678Z",
            "Montajes Moncayo S.L.", "B12345674", "Planta Norte", new DateOnly(2026, 3, 1), new DateOnly(2027, 3, 1),
            EstadoVigenciaDocumento.VenceEnFecha, SoloConclusionAptitud: false, SubidoPorQuienValida: false,
            SubidoUtc: new DateTime(2026, 3, 2, 9, 30, 0, DateTimeKind.Utc));

    private static Guid IdFila(DocumentoPendienteInboundDto documento) =>
        ServicioValidacionInboundConBackend.IdDeFila(documento.ContratoAccesoId, documento.DocumentoOrigenId);

    private sealed class LineaDePrueba : ILineaInboundVigente
    {
        public bool Vigente { get; set; } = true;
        public bool Falla { get; init; }

        public Task<bool> EstaVigenteAsync(CancellationToken cancellationToken = default) =>
            Falla ? throw new InvalidOperationException("Fallo de la línea Inbound") : Task.FromResult(Vigente);
    }

    private sealed class UsuarioInbound(string rol, PapelActivo papel) : ICurrentUserService
    {
        private readonly string _rolOrigen = rol;
        public string RolEfectivo { get; set; } = rol;

        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(RolEfectivo);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>(_rolOrigen);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
    }
}
