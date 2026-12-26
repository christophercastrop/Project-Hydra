using System.Globalization;
using Bunit;
using CaeManager.Application.AsistenteIa.Candidatos;
using CaeManager.Application.AsistenteIa.Edicion;
using CaeManager.Application.AsistenteIa.Ordenes;
using CaeManager.Application.AsistenteIa.Queries.PreguntarAlAsistente;
using CaeManager.Application.AsistenteIa.Queries.ProponerPlan;
using CaeManager.Application.AsistenteIa.Tareas.Commands;
using CaeManager.Application.AsistenteIa.Tareas.Queries;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Domain.AsistenteIa;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.AsistenteIa;
using CaeManager.Infrastructure.Comunicaciones;
using CaeManager.Web.Features.AsistenteIa;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Tests;

/// <summary>El Tenant efectivo del circuito, que una prueba puede cambiar en mitad de la conversación (revocación).</summary>
internal sealed class TenantEfectivoDePrueba(Guid? tenantId) : ITenantActual
{
    public Guid? TenantId { get; set; } = tenantId;
}

internal sealed class ActorDeVegaDePrueba(TipoViaAcceso via = TipoViaAcceso.Normal) : IActorAuditoria
{
    public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(new ActorAuditoria(Guid.NewGuid(), null, via, null));
    public ActorAuditoria? ObtenerSiYaEstaResuelto() => null;
}

internal sealed class UsuarioDeVegaDePrueba(Guid? tenantOrigenId = null, PapelActivo papel = PapelActivo.SinPapel)
    : ICurrentUserService
{
    public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
    public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(null);
    public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(null);
    public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>(null);
    public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult(tenantOrigenId);
    public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(false);
}

/// <summary>
/// La interfaz del agente del asistente: propone, no ejecuta. Se prueba con un mediador
/// de guion (no hay red ni proveedor de IA): lo que importa aquí es qué se manda, en qué
/// orden y qué deja confirmar el Enter.
/// </summary>
public class AsistenteIaAgenteTests : BunitContext
{
    private sealed class MediadorDeGuion : IMediator
    {
        public List<object> Recibidos { get; } = [];

        public Dictionary<Type, Func<object, object>> Guion { get; } = [];

        public IEnumerable<T> De<T>() => Recibidos.OfType<T>();

        /// <summary>Si está puesta, las respuestas esperan a que termine: deja una orden en vuelo.</summary>
        public Task? Retener { get; set; }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Recibidos.Add(request);
            if (!Guion.TryGetValue(request.GetType(), out var respuesta))
                throw new InvalidOperationException($"El guion no contempla {request.GetType().Name}.");
            return Retener is { } retener ? ResponderDespues(retener) : Task.FromResult((TResponse)respuesta(request));

            async Task<TResponse> ResponderDespues(Task espera)
            {
                await espera;
                return (TResponse)respuesta(request);
            }
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    private static readonly Guid TenantA = Guid.NewGuid();
    private static readonly Guid TenantB = Guid.NewGuid();
    private static readonly Guid TareaId = Guid.NewGuid();
    private static readonly Guid VersionTarea = Guid.NewGuid();

    private static readonly TenantDeCarteraDto A = new(TenantA, "Hotel Mirador", true);
    private static readonly TenantDeCarteraDto B = new(TenantB, "Industrias Norte", false);

    private readonly MediadorDeGuion _mediador = new();
    private readonly TenantEfectivoDePrueba _tenantEfectivo = new(TenantA);

    public AsistenteIaAgenteTests()
    {
        Services.AddLocalization();
        Services.AddSingleton<IActorAuditoria>(new ActorDeVegaDePrueba());
        Services.AddScoped<AsistenteIaService>();
        Services.AddSingleton<IMediator>(_mediador);
        Services.AddSingleton<ISanitizadorHtmlService, GanssSanitizadorHtmlService>();
        Services.AddSingleton<IClienteActivoSeleccionado>(new SeleccionEmpresaGestionadaDePrueba(TenantA));
        Services.AddSingleton<ITenantActual>(_tenantEfectivo);
        Services.AddSingleton<ICurrentUserService>(new UsuarioDeVegaDePrueba(TenantB));
        AddAuthorization().SetAuthorized("laura.perez@consultora.es");
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    [Theory]
    [InlineData(false, "es-ES", "El asistente no está disponible en una sesión de soporte.")]
    [InlineData(true, "es-ES", "El asistente no está disponible en una sesión de soporte.")]
    [InlineData(false, "ca-ES", "L'assistent no està disponible en una sessió de suport.")]
    [InlineData(true, "ca-ES", "L'assistent no està disponible en una sessió de suport.")]
    public async Task Una_Sesion_Privilegiada_desactiva_la_pregunta_en_panel_y_pantalla(bool pantallaCompleta, string cultura, string mensaje)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultura);
            Configurar(anthropic: true, agenteReal: false);
            GuionDeEmpresa();
            Services.AddSingleton<IActorAuditoria>(new ActorDeVegaDePrueba(TipoViaAcceso.SesionPrivilegiada));

            var panel = pantallaCompleta
                ? Render<AsistenteIa>(p => p.Add(c => c.PantallaCompleta, true))
                : await AbrirAsync();

            panel.Find("textarea.asistente-textarea").HasAttribute("disabled").Should().BeTrue();
            panel.Find("button.asistente-boton-enviar").HasAttribute("disabled").Should().BeTrue();
            panel.FindAll("[role=note]").Should().Contain(n => n.TextContent == mensaje);
            var ejemplos = panel.FindAll("button.vega-ejemplo");
            ejemplos.Should().NotBeEmpty().And.OnlyContain(e => e.HasAttribute("disabled"));
            await ejemplos.First().ClickAsync();
            await EnviarAsync(panel, "Pregunta de prueba");
            await panel.Find("textarea.asistente-textarea").KeyDownAsync(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Enter" });
            _mediador.De<PreguntarAlAsistenteQuery>().Should().BeEmpty();
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    private void Configurar(bool anthropic, bool agenteReal, bool agenteActivo = true)
    {
        Services.AddSingleton<IOptions<AnthropicOptions>>(Options.Create(new AnthropicOptions
        {
            ApiKey = anthropic && agenteReal ? "sk-ant-de-prueba" : null,
            AgenteActivo = agenteReal && agenteActivo,
        }));
        if (anthropic && !agenteReal) Services.AddSingleton(new CaeManager.Infrastructure.DependencyInjection.MarcaAsistenteDePruebas());
        Services.AddScoped<DisponibilidadAsistente>();
    }

    private static DatoPropuestoDto Resuelto(string campo, string nombre, Guid tenant) =>
        new(campo, "d", true, Guid.NewGuid(), nombre, tenant, 90, null);

    private static PlanPropuestoDto PlanConfirmable() => new(
        SituacionPlan.Propuesto, CatalogoOrdenesAsistente.ReclamarDocumentacion, 91,
        [Resuelto("destinatario", "Montajes Ebro S.A.", TenantA)],
        new TenantDestinoDto(SituacionTenantDestino.Unico, A, [], "El Tenant abierto."),
        Ejecutable: true, Limitacion: null);

    private static PlanPropuestoDto PlanMezcla() => new(
        SituacionPlan.Propuesto, CatalogoOrdenesAsistente.AltaCentro, 88,
        [Resuelto("cliente_empresarial", "Cliente de A", TenantA)],
        new TenantDestinoDto(SituacionTenantDestino.Mezcla, null, [A, B], "Junta datos de Hotel Mirador e Industrias Norte."),
        Ejecutable: true, Limitacion: null);

    private static TareaAsistenteDto Tarea() => new(
        TareaId, VersionTarea, EstadoTareaAsistente.PlanListo, DateTime.UtcNow, DateTime.UtcNow, null, [], []);

    /// <summary>Guion del camino feliz: la Tarea se crea, el motor propone <paramref name="plan"/> y se guarda.</summary>
    private void GuionDeAgente(PlanPropuestoDto plan)
    {
        _mediador.Guion[typeof(CrearTareaAsistenteCommand)] = _ => Result.Exito(TareaId);
        _mediador.Guion[typeof(ProponerPlanDeTareaAsistenteCommand)] = _ => Result.Exito(plan);
        _mediador.Guion[typeof(ObtenerCandidatosAsistenteQuery)] =
            _ => new CandidatosAsistenteDto([A, B], new Dictionary<string, IReadOnlyList<CandidatoSelladoDto>>());
        _mediador.Guion[typeof(GuardarPlanTareaAsistenteCommand)] = _ => Result.Exito();
        _mediador.Guion[typeof(ObtenerTareaAsistenteQuery)] = _ => Result.Exito(Tarea());
        _mediador.Guion[typeof(ConfirmarPlanTareaAsistenteCommand)] = _ => Result.Exito();
        _mediador.Guion[typeof(DescartarTareaAsistenteCommand)] = _ => Result.Exito();
        _mediador.Guion[typeof(ObtenerOpcionesPlanAsistenteQuery)] = _ => OpcionesPlanAsistenteDto.Vacias;
        _mediador.Guion[typeof(EjecutarPlanTareaAsistenteCommand)] = _ => Result.Exito(new EjecucionPlanAsistenteDto(true, []));
        GuionDeEmpresa();
    }

    /// <summary>La Empresa gestionada que enseña el selector del menú: la pastilla «Trabajando en».</summary>
    private void GuionDeEmpresa() =>
        _mediador.Guion[typeof(ObtenerClientesAutorizadosQuery)] = _ => (IReadOnlyList<ClienteAutorizadoDto>)
            [new ClienteAutorizadoDto(TenantA, "Hotel Mirador", EsOrigen: false, EsGestionadoPorOperacion: true), new ClienteAutorizadoDto(TenantB, "Industrias Norte", EsOrigen: true)];

    private async Task<IRenderedComponent<AsistenteIa>> AbrirAsync()
    {
        var panel = Render<AsistenteIa>();
        await panel.InvokeAsync(() => Services.GetRequiredService<AsistenteIaService>().Abrir());
        return panel;
    }

    private static async Task EnviarAsync(IRenderedComponent<AsistenteIa> panel, string texto)
    {
        await panel.Find("textarea.asistente-textarea").InputAsync(texto);
        await panel.Find("button.asistente-boton-enviar").ClickAsync();
    }

    // ---- Papel: el asistente es de Outbound ----------------------------------------------------

    [Theory]
    [InlineData(PapelActivo.Inbound)]
    [InlineData(PapelActivo.OperacionQueYaNoAutoriza)]
    public async Task Con_un_papel_que_no_admite_Outbound_el_panel_del_asistente_no_se_pinta(PapelActivo papel)
    {
        Configurar(anthropic: true, agenteReal: false);
        GuionDeEmpresa();
        Services.AddSingleton<ICurrentUserService>(new UsuarioDeVegaDePrueba(TenantB, papel));

        var panel = await AbrirAsync();

        panel.FindAll("textarea.asistente-textarea").Should().BeEmpty(
            "el asistente es de Outbound (registro de ADR-013) y se niega con el mismo criterio que sus páginas");
    }

    [Theory]
    [InlineData(PapelActivo.Outbound)]
    [InlineData(PapelActivo.TenantDeOrigen)]
    [InlineData(PapelActivo.SinPapel)]
    public async Task Con_un_papel_que_admite_Outbound_el_panel_del_asistente_se_pinta(PapelActivo papel)
    {
        Configurar(anthropic: true, agenteReal: false);
        GuionDeEmpresa();
        Services.AddSingleton<ICurrentUserService>(new UsuarioDeVegaDePrueba(TenantB, papel));

        var panel = await AbrirAsync();

        panel.FindAll("textarea.asistente-textarea").Should().ContainSingle("control positivo del test de arriba");
    }

    // ---- Disponibilidad: el doble de consultas --------------------------------------------------

    [Fact]
    public async Task Con_el_doble_de_consultas_el_panel_avisa_y_solo_ofrece_las_consultas()
    {
        Configurar(anthropic: true, agenteReal: false);

        var panel = await AbrirAsync();

        panel.Find(".asistente-nota").TextContent.Should().Be("Pedir gestiones al asistente no está disponible en este entorno.");
        panel.FindAll(".asistente-modos").Should().BeEmpty("sin agente no hay nada entre lo que elegir");
        panel.FindAll("button[aria-label='Borradores y conversaciones anteriores']").Should().BeEmpty();
        panel.Find("textarea.asistente-textarea").GetAttribute("aria-label").Should().Be("Mensaje para Vega");
    }

    [Fact]
    public async Task Con_el_doble_de_consultas_una_pregunta_nunca_toca_el_agente()
    {
        Configurar(anthropic: true, agenteReal: false);
        _mediador.Guion[typeof(PreguntarAlAsistenteQuery)] = _ => Result.Exito("Respuesta normativa.");

        var panel = await AbrirAsync();
        await EnviarAsync(panel, "¿Qué es un plan de seguridad?");

        panel.Find(".asistente-mensaje-markdown").TextContent.Should().Contain("Respuesta normativa.");
        _mediador.Recibidos.Where(r => r is not ObtenerClientesAutorizadosQuery).Should().ContainSingle().Which.Should().BeOfType<PreguntarAlAsistenteQuery>(
            "con el doble de consultas no se crea ninguna Tarea ni se pide ningún plan");
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public void El_agente_necesita_la_clave_de_Anthropic_y_el_interruptor(bool clave, bool activo, bool disponible)
    {
        Configurar(anthropic: clave, agenteReal: true, agenteActivo: activo);

        Services.GetRequiredService<DisponibilidadAsistente>().AgenteDisponible
            .Should().Be(disponible, "la clave sola no enciende el agente: hace falta Anthropic:AgenteActivo");
    }

    [Fact]
    public async Task Con_la_clave_y_sin_el_interruptor_Vega_abre_en_Consulta_y_no_ofrece_el_agente()
    {
        Configurar(anthropic: true, agenteReal: true, agenteActivo: false);
        GuionDeEmpresa();

        var panel = await AbrirAsync();

        panel.FindAll(".asistente-modos").Should().BeEmpty("sin el agente no hay modos que elegir");
        panel.FindAll("p.asistente-nota").Should().ContainSingle("se avisa de que el agente no está disponible");
    }

    // ---- Plan: mostrar, confirmar, descartar -------------------------------------------------

    [Fact]
    public async Task Una_orden_se_guarda_antes_de_pedir_el_plan_y_el_plan_se_muestra()
    {
        Configurar(anthropic: true, agenteReal: true);
        GuionDeAgente(PlanConfirmable());

        var panel = await AbrirAsync();
        await EnviarAsync(panel, "reclama la documentación a Montajes Ebro");

        var orden = _mediador.Recibidos.Select(r => r.GetType()).ToList();
        orden.IndexOf(typeof(CrearTareaAsistenteCommand)).Should().BeLessThan(orden.IndexOf(typeof(ProponerPlanDeTareaAsistenteCommand)),
            "la escritura tiene que estar autorizada antes de que el texto llegue al proveedor");
        _mediador.De<CrearTareaAsistenteCommand>().Single().TextoOriginal.Should().Be("reclama la documentación a Montajes Ebro");

        panel.Find(".plan").GetAttribute("aria-label").Should().Be("Reclamar documentación");
        panel.Find(".plan-chip").GetAttribute("aria-label").Should().Be("Se ejecutará en la empresa gestionada Hotel Mirador");
        panel.Find(".plan-dato").TextContent.Should().Contain("Montajes Ebro S.A.");
        panel.Find(".plan-pastilla").TextContent.Should().Be("Listo para confirmar");
        panel.FindAll(".plan-pasos li").Should().HaveCount(2);
        panel.Find(".plan-confirmar").GetAttribute("aria-disabled").Should().Be("false");
    }

    [Fact]
    public async Task Confirmar_manda_la_version_que_la_persona_ve_y_despues_ejecuta_el_plan()
    {
        Configurar(anthropic: true, agenteReal: true);
        GuionDeAgente(PlanConfirmable());
        var panel = await AbrirAsync();
        await EnviarAsync(panel, "reclama");

        await panel.Find(".plan-confirmar").ClickAsync();

        var confirmacion = _mediador.De<ConfirmarPlanTareaAsistenteCommand>().Single();
        confirmacion.TareaId.Should().Be(TareaId);
        confirmacion.VersionVista.Should().Be(VersionTarea);
        var ejecucion = _mediador.De<EjecutarPlanTareaAsistenteCommand>().Single();
        ejecucion.TareaId.Should().Be(TareaId);
        _mediador.Recibidos.IndexOf(confirmacion).Should().BeLessThan(
            _mediador.Recibidos.IndexOf(ejecucion), "solo se ejecuta lo que la persona ya confirmó");
        panel.FindAll(".plan-cerrado .plan-acciones").Should().BeEmpty("la ejecución terminó: no queda nada que reintentar");
    }

    [Fact]
    public async Task Enter_con_la_caja_vacia_confirma_el_plan_pendiente()
    {
        Configurar(anthropic: true, agenteReal: true);
        GuionDeAgente(PlanConfirmable());
        var panel = await AbrirAsync();
        await EnviarAsync(panel, "reclama");

        await panel.Find("textarea.asistente-textarea").KeyDownAsync(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Enter" });

        _mediador.De<ConfirmarPlanTareaAsistenteCommand>().Should().ContainSingle();
    }

    [Fact]
    public async Task Los_controles_del_plan_detienen_el_teclado_para_que_Enter_sobre_ellos_no_confirme()
    {
        Configurar(anthropic: true, agenteReal: true);
        GuionDeAgente(PlanConfirmable());
        var panel = await AbrirAsync();
        await EnviarAsync(panel, "reclama");

        // bUnit no reproduce el burbujeo detenido por :stopPropagation; lo que se puede
        // demostrar aquí es que todos los controles del plan lo declaran, que es lo que
        // impide que el keydown llegue al manejador de Enter del grupo.
        var controles = panel.FindAll(".plan button, .plan select, .plan input");
        controles.Should().HaveCountGreaterThanOrEqualTo(3);
        controles.Should().OnlyContain(c => c.OuterHtml.Contains("onkeydown:stoppropagation"));
        _mediador.De<ConfirmarPlanTareaAsistenteCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Un_plan_que_mezcla_dos_Tenants_se_ve_bloqueado_y_ni_el_clic_ni_el_Enter_lo_confirman()
    {
        Configurar(anthropic: true, agenteReal: true);
        GuionDeAgente(PlanMezcla());
        var panel = await AbrirAsync();
        await EnviarAsync(panel, "alta de centro");

        panel.Find(".plan-aviso-peligro").TextContent.Should().Contain("mezcla datos de dos organizaciones");
        panel.Find(".plan-pastilla").TextContent.Should().Be("Bloqueado");
        panel.Find(".plan-confirmar").GetAttribute("aria-disabled").Should().Be("true");

        await panel.Find(".plan-confirmar").ClickAsync();
        await panel.Find(".plan").KeyDownAsync(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Enter" });
        await panel.Find("textarea.asistente-textarea").KeyDownAsync(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Enter" });

        _mediador.De<ConfirmarPlanTareaAsistenteCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Un_plan_que_no_se_pudo_guardar_no_se_puede_confirmar()
    {
        Configurar(anthropic: true, agenteReal: true);
        GuionDeAgente(PlanConfirmable());
        _mediador.Guion[typeof(GuardarPlanTareaAsistenteCommand)] = _ => Result.Fallo(Error.Crear("X.Guardar", "No se pudo guardar el plan."));
        var panel = await AbrirAsync();
        await EnviarAsync(panel, "reclama");

        panel.Find(".plan-aviso-peligro").TextContent.Should().Contain("No se pudo guardar el plan.");
        panel.Find(".plan-confirmar").GetAttribute("aria-disabled").Should().Be("true");
        await panel.Find(".plan-confirmar").ClickAsync();
        _mediador.De<ConfirmarPlanTareaAsistenteCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Cambiar_el_Tenant_en_el_desplegable_vuelve_a_pedir_el_plan_con_ese_Tenant_y_lo_guarda_en_la_misma_Tarea()
    {
        Configurar(anthropic: true, agenteReal: true);
        GuionDeAgente(PlanConfirmable());
        var panel = await AbrirAsync();
        await EnviarAsync(panel, "reclama");

        await panel.Find(".plan-tenants select").ChangeAsync(TenantB.ToString());

        var peticiones = _mediador.De<ProponerPlanDeTareaAsistenteCommand>().ToList();
        peticiones.Should().HaveCount(2);
        peticiones[1].TenantElegido.Should().Be(TenantB);
        _mediador.De<GuardarPlanTareaAsistenteCommand>().Select(g => g.TareaId).Should().OnlyContain(id => id == TareaId).And.HaveCount(2);
        _mediador.De<CrearTareaAsistenteCommand>().Should().ContainSingle();
    }

    [Fact]
    public async Task Descartar_el_plan_descarta_la_Tarea()
    {
        Configurar(anthropic: true, agenteReal: true);
        GuionDeAgente(PlanConfirmable());
        var panel = await AbrirAsync();
        await EnviarAsync(panel, "reclama");

        await panel.Find(".plan-descartar").ClickAsync();

        _mediador.De<DescartarTareaAsistenteCommand>().Should().ContainSingle().Which.TareaId.Should().Be(TareaId);
        panel.Find(".plan-cerrado").TextContent.Should().Contain("No se ha hecho nada");
    }

    // ---- Fallos y control por Tenant ---------------------------------------------------------

    [Fact]
    public async Task Sin_autorizacion_para_guardar_la_Tarea_el_texto_no_sale_hacia_el_proveedor()
    {
        Configurar(anthropic: true, agenteReal: true);
        GuionDeAgente(PlanConfirmable());
        _mediador.Guion[typeof(CrearTareaAsistenteCommand)] = _ => Result.Fallo<Guid>(Error.Crear("Autorizacion.Denegada", "No tienes permiso."));
        var panel = await AbrirAsync();
        await EnviarAsync(panel, "reclama");

        panel.Find(".asistente-mensaje-error").TextContent.Should().Be("No tienes permiso.");
        _mediador.De<ProponerPlanDeTareaAsistenteCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_instruccion_de_IA_vigente_se_dice_y_no_queda_ningun_borrador()
    {
        Configurar(anthropic: true, agenteReal: true);
        GuionDeAgente(PlanConfirmable());
        _mediador.Guion[typeof(ProponerPlanDeTareaAsistenteCommand)] = _ => Result.Fallo<PlanPropuestoDto>(
            Error.Crear("AsistenteIa.SinInstruccion", "Esta organización todavía no tiene una instrucción de tratamiento con IA vigente."));
        var panel = await AbrirAsync();
        await EnviarAsync(panel, "reclama");

        panel.Find(".asistente-mensaje-error").TextContent.Should().Contain("instrucción de tratamiento con IA");
        panel.FindAll(".plan").Should().BeEmpty();
        _mediador.De<DescartarTareaAsistenteCommand>().Should().ContainSingle().Which.TareaId.Should().Be(TareaId);
    }

    [Fact]
    public async Task Una_orden_no_entendida_avisa_y_descarta_la_Tarea()
    {
        Configurar(anthropic: true, agenteReal: true);
        GuionDeAgente(PlanConfirmable());
        _mediador.Guion[typeof(ProponerPlanDeTareaAsistenteCommand)] =
            _ => Result.Exito(new PlanPropuestoDto(SituacionPlan.NoEntendido, null, 5, [], null, false, null));
        var panel = await AbrirAsync();
        await EnviarAsync(panel, "qué tiempo hace");

        panel.Find(".asistente-mensaje-aviso[role=status]").TextContent.Should().Be(
            "No tengo una respuesta segura para eso en Hotel Mirador. Prueba a decirlo de otra forma o búscalo con Ctrl+K.");
        panel.FindAll(".plan").Should().BeEmpty();
        _mediador.De<DescartarTareaAsistenteCommand>().Should().ContainSingle();
    }

    // ---- Historial de borradores -------------------------------------------------------------

    [Fact]
    public async Task El_historial_lista_los_borradores_abiertos_y_permite_descartarlos()
    {
        Configurar(anthropic: true, agenteReal: true);
        GuionDeAgente(PlanConfirmable());
        var borrador = new ResumenTareaAsistenteDto(TareaId, EstadoTareaAsistente.PlanEnBorrador, "alta de un centro", DateTime.UtcNow);
        _mediador.Guion[typeof(ListarTareasAsistenteQuery)] = _ => Result.Exito<IReadOnlyList<ResumenTareaAsistenteDto>>([borrador]);
        var panel = await AbrirAsync();

        await panel.Find("button[aria-label='Borradores y conversaciones anteriores']").ClickAsync();

        panel.Find(".asistente-borrador-texto").TextContent.Should().Be("alta de un centro");
        panel.Find(".asistente-borrador-estado").TextContent.Should().Be("Borrador: falta algo");

        await panel.Find(".asistente-borrador-descartar").ClickAsync();
        _mediador.De<DescartarTareaAsistenteCommand>().Should().ContainSingle().Which.TareaId.Should().Be(TareaId);
    }

    [Fact]
    public async Task Dos_clics_en_Descartar_del_historial_mandan_una_sola_orden()
    {
        Configurar(anthropic: true, agenteReal: true);
        GuionDeAgente(PlanConfirmable());
        var borrador = new ResumenTareaAsistenteDto(TareaId, EstadoTareaAsistente.PlanEnBorrador, "alta de un centro", DateTime.UtcNow);
        _mediador.Guion[typeof(ListarTareasAsistenteQuery)] = _ => Result.Exito<IReadOnlyList<ResumenTareaAsistenteDto>>([borrador]);
        var panel = await AbrirAsync();
        await panel.Find("button[aria-label='Borradores y conversaciones anteriores']").ClickAsync();
        var enVuelo = new TaskCompletionSource();
        _mediador.Retener = enVuelo.Task;

        var primero = panel.Find(".asistente-borrador-descartar").ClickAsync(new MouseEventArgs());
        panel.Find(".asistente-borrador-descartar").HasAttribute("disabled").Should().BeTrue();
        var segundo = panel.Find(".asistente-borrador-descartar").ClickAsync(new MouseEventArgs());
        await panel.InvokeAsync(enVuelo.SetResult);
        await primero;
        await segundo;

        _mediador.De<DescartarTareaAsistenteCommand>().Should().ContainSingle();
        panel.Find(".asistente-borrador-descartar").HasAttribute("disabled").Should().BeFalse("al terminar se puede volver a usar");
    }

    [Fact]
    public async Task Un_plan_confirmado_que_quedo_a_medias_se_reintenta_desde_el_historial()
    {
        Configurar(anthropic: true, agenteReal: true);
        GuionDeAgente(PlanConfirmable());
        var aMedias = new ResumenTareaAsistenteDto(TareaId, EstadoTareaAsistente.Confirmada, "alta de Lucía", DateTime.UtcNow);
        _mediador.Guion[typeof(ListarTareasAsistenteQuery)] = _ => Result.Exito<IReadOnlyList<ResumenTareaAsistenteDto>>([aMedias]);
        _mediador.Guion[typeof(EjecutarPlanTareaAsistenteCommand)] = _ => Result.Exito(new EjecucionPlanAsistenteDto(false,
            [new PasoEjecutadoDto(Guid.NewGuid(), 2, "CrearAsignacionCommand", EstadoPasoTareaAsistente.Fallido, null, "El centro no es de tu cartera.")]));
        var panel = await AbrirAsync();

        await panel.Find("button[aria-label='Borradores y conversaciones anteriores']").ClickAsync();
        await panel.Find(".asistente-borrador-reintentar").ClickAsync();

        _mediador.De<EjecutarPlanTareaAsistenteCommand>().Should().ContainSingle().Which.TareaId.Should().Be(TareaId);
        panel.Find(".asistente-mensaje-error").TextContent.Should().Be("El centro no es de tu cartera.");
    }

    [Fact]
    public async Task Un_borrador_sin_confirmar_no_ofrece_reintentar()
    {
        Configurar(anthropic: true, agenteReal: true);
        GuionDeAgente(PlanConfirmable());
        var borrador = new ResumenTareaAsistenteDto(TareaId, EstadoTareaAsistente.PlanEnBorrador, "alta de un centro", DateTime.UtcNow);
        _mediador.Guion[typeof(ListarTareasAsistenteQuery)] = _ => Result.Exito<IReadOnlyList<ResumenTareaAsistenteDto>>([borrador]);
        var panel = await AbrirAsync();

        await panel.Find("button[aria-label='Borradores y conversaciones anteriores']").ClickAsync();

        panel.FindAll(".asistente-borrador-reintentar").Should().BeEmpty();
    }

    // ---- Accesibilidad -----------------------------------------------------------------------

    [Fact]
    public async Task Todos_los_controles_del_panel_con_agente_tienen_nombre_accesible()
    {
        Configurar(anthropic: true, agenteReal: true);
        GuionDeAgente(PlanConfirmable());
        var panel = await AbrirAsync();
        await EnviarAsync(panel, "reclama");

        panel.Find("textarea.asistente-textarea").GetAttribute("aria-label").Should().Be("Mensaje para Vega");
        foreach (var boton in panel.FindAll("button"))
            (boton.GetAttribute("aria-label") ?? boton.TextContent).Trim().Should().NotBeEmpty($"botón {boton.OuterHtml}");
        var tenant = panel.Find(".plan-tenants select");
        panel.FindAll($"label[for='{tenant.Id}']").Should().ContainSingle("el desplegable de Tenant se nombra con su etiqueta");
    }

    // ---- Vega: panel, atajos, modos y contexto -------------------------------------------

    [Fact]
    public async Task El_panel_es_complementario_y_no_modal()
    {
        Configurar(anthropic: true, agenteReal: true);
        GuionDeEmpresa();

        var panel = await AbrirAsync();

        var aside = panel.Find("aside.vega-panel");
        aside.GetAttribute("role").Should().Be("complementary");
        aside.HasAttribute("aria-modal").Should().BeFalse("Vega acompaña a la pantalla, no la bloquea");
        aside.GetAttribute("aria-labelledby").Should().Be("vega-titulo");
        panel.FindAll("[role=dialog]").Should().BeEmpty();
        panel.FindAll(".asistente-superposicion").Should().BeEmpty("sin velo: el contenido sigue usable");
    }

    [Fact]
    public async Task Ctrl_I_abre_y_pliega_Vega_y_al_plegar_el_foco_vuelve_al_boton()
    {
        Configurar(anthropic: true, agenteReal: true);
        GuionDeEmpresa();
        var panel = Render<AsistenteIa>();
        panel.FindAll("aside.vega-panel").Should().BeEmpty("Vega empieza plegado");

        await panel.InvokeAsync(() => panel.Instance.AlternarDesdeJs());
        panel.WaitForAssertion(() => panel.FindAll("aside.vega-panel").Should().ContainSingle());
        JSInterop.VerifyInvoke("marcarAbierto");

        await panel.InvokeAsync(() => panel.Instance.AlternarDesdeJs());
        panel.WaitForAssertion(() => panel.FindAll("aside.vega-panel").Should().BeEmpty());
        JSInterop.VerifyInvoke("enfocarBoton");
    }

    [Fact]
    public void Ctrl_I_queda_registrado_como_atajo_global()
    {
        Configurar(anthropic: true, agenteReal: true);

        Render<AsistenteIa>();

        JSInterop.VerifyInvoke("registrarAtajo");
    }

    [Fact]
    public async Task Esc_dentro_del_panel_pliega_Vega()
    {
        Configurar(anthropic: true, agenteReal: true);
        GuionDeEmpresa();
        var panel = await AbrirAsync();

        await panel.Find("textarea.asistente-textarea").KeyDownAsync(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Escape" });

        panel.WaitForAssertion(() => panel.FindAll("aside.vega-panel").Should().BeEmpty());
        Services.GetRequiredService<AsistenteIaService>().Abierto.Should().BeFalse();
        JSInterop.VerifyInvoke("enfocarBoton");
    }

    [Fact]
    public async Task En_la_pantalla_completa_Esc_y_Ctrl_I_no_pliegan_nada()
    {
        Configurar(anthropic: true, agenteReal: true);
        GuionDeEmpresa();

        // Vega abierto antes de entrar: en la pantalla completa el panel se ve siempre, así que lo
        // que prueba que Esc y Ctrl+I no pliegan nada es que el estado compartido siga abierto.
        var servicio = Services.GetRequiredService<AsistenteIaService>();
        servicio.Abrir();

        var pantalla = Render<AsistenteIa>(p => p.Add(c => c.PantallaCompleta, true));
        await pantalla.Find("textarea.asistente-textarea").KeyDownAsync(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Escape" });
        await pantalla.InvokeAsync(() => pantalla.Instance.AlternarDesdeJs());

        servicio.Abierto.Should().BeTrue("ni Esc ni Ctrl+I pliegan Vega en la pantalla completa");
        JSInterop.VerifyNotInvoke("enfocarBoton");

        pantalla.FindAll("aside.vega-panel").Should().ContainSingle();
        pantalla.Find("aside.vega-panel").HasAttribute("data-vega-pantalla").Should().BeTrue();
        pantalla.FindAll(".vega-plegar, .vega-pantalla-completa").Should().BeEmpty();
        pantalla.Find(".vega-pista-campo").TextContent.Should().Be("Enter envía · Mayús+Enter nueva línea");
    }

    [Fact]
    public async Task Cada_respuesta_lleva_la_etiqueta_de_su_modo_con_su_explicacion()
    {
        Configurar(anthropic: true, agenteReal: true);
        GuionDeAgente(PlanConfirmable());
        _mediador.Guion[typeof(PreguntarAlAsistenteQuery)] = _ => Result.Exito("La formación del art. 19.");
        var panel = await AbrirAsync();

        await EnviarAsync(panel, "reclama la documentación a Montajes Ebro");
        await panel.FindAll(".asistente-modo")[1].ClickAsync();
        await EnviarAsync(panel, "¿Qué formación hace falta?");

        var modos = panel.FindAll(".vega-a .vega-modo");
        modos.Should().HaveCount(2);
        modos[0].TextContent.Trim().Should().Be("Operativo");
        modos[0].GetAttribute("data-tooltip").Should().Be("Prepara un plan con los pasos. No se ejecuta hasta que pulsas Confirmar.");
        modos[1].TextContent.Trim().Should().Be("Consulta PRL");
        modos[1].GetAttribute("data-tooltip").Should().Be("Responde sobre normativa de prevención. No usa datos de ninguna Empresa.");
        modos[1].GetAttribute("tabindex").Should().Be("0", "el tooltip también se alcanza con el teclado");
    }

    [Fact]
    public async Task La_pastilla_Trabajando_en_muestra_la_Empresa_gestionada_actual()
    {
        Configurar(anthropic: true, agenteReal: true);
        GuionDeEmpresa();

        var panel = await AbrirAsync();

        panel.WaitForAssertion(() => panel.Find(".vega-contexto").TextContent.Should().Contain("Trabajando en"));
        var chip = panel.Find(".vega-chip");
        chip.TextContent.Should().Contain("Hotel Mirador").And.Contain("HM");
        // Veraz en los dos modos: en Operativo el plan puede ir a otra Empresa de la cartera.
        chip.GetAttribute("data-tooltip").Should().StartWith("Empresa gestionada de esta sesión: Hotel Mirador.")
            .And.NotContain("solo usa los datos");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_pregunta_rechazada_en_Consulta_no_se_queda_en_el_historial_que_se_reenvia(bool porValidacion)
    {
        Configurar(anthropic: true, agenteReal: false);
        GuionDeEmpresa();
        _mediador.Guion[typeof(PreguntarAlAsistenteQuery)] = _ => porValidacion
            ? throw new FluentValidation.ValidationException(
                [new FluentValidation.Results.ValidationFailure("Historial", "La pregunta no puede superar los 4000 caracteres.")])
            : Result.Fallo<string>(Error.Crear("AsistenteIa.CuotaUsuario", "Has agotado tu cuota de preguntas al asistente."));
        var panel = await AbrirAsync();

        await EnviarAsync(panel, "Pregunta rechazada");
        panel.Find(".asistente-mensaje-error").TextContent.Should().NotBeEmpty();
        Services.GetRequiredService<AsistenteIaService>().Historial.Should().BeEmpty("la rechazada no es un turno de la conversación");

        _mediador.Guion[typeof(PreguntarAlAsistenteQuery)] = _ => Result.Exito("Respuesta normativa.");
        await EnviarAsync(panel, "Pregunta aceptada");

        _mediador.De<PreguntarAlAsistenteQuery>().Last().Historial.Should().ContainSingle()
            .Which.Should().Be(new MensajeChatDto(RolMensajeChat.Usuario, "Pregunta aceptada"));
        Services.GetRequiredService<AsistenteIaService>().Historial.Should().Equal(
            new MensajeChatDto(RolMensajeChat.Usuario, "Pregunta aceptada"),
            new MensajeChatDto(RolMensajeChat.Asistente, "Respuesta normativa."));
    }

    [Theory]
    [InlineData("es-ES", true, "Tu organización en esta sesión: Industrias Norte.")]
    [InlineData("es-ES", false, "Empresa gestionada de esta sesión: Hotel Mirador.")]
    [InlineData("ca-ES", true, "La teva organització en aquesta sessió: Industrias Norte.")]
    [InlineData("ca-ES", false, "Empresa gestionada d'aquesta sessió: Hotel Mirador.")]
    public async Task Textos_del_contexto_distinguen_el_Tenant_de_origen_del_gestionado(string idioma, bool enOrigen, string inicioTooltip)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            Configurar(anthropic: true, agenteReal: false);
            GuionDeEmpresa();
            _tenantEfectivo.TenantId = enOrigen ? TenantB : TenantA;

            var panel = await AbrirAsync();

            panel.WaitForAssertion(() =>
            {
                var chip = panel.Find(".vega-chip");
                chip.GetAttribute("data-tooltip").Should().StartWith(inicioTooltip);
                chip.GetAttribute("aria-label").Should().Be(chip.GetAttribute("data-tooltip"));
                if (enOrigen)
                    chip.GetAttribute("data-tooltip").Should().NotContain("Empresa gestionada");
            });
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Theory]
    [InlineData("es-ES", true, "Ahora estás trabajando en tu organización")]
    [InlineData("es-ES", false, "La Empresa gestionada ha cambiado")]
    [InlineData("ca-ES", true, "Ara estàs treballant a la teva organització")]
    [InlineData("ca-ES", false, "L'Empresa gestionada ha canviat")]
    public async Task Aviso_al_cambiar_el_Tenant_efectivo_distingue_el_destino(string idioma, bool volverAlOrigen, string inicioAviso)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            Configurar(anthropic: true, agenteReal: false);
            GuionDeEmpresa();
            _tenantEfectivo.TenantId = volverAlOrigen ? TenantA : TenantB;
            var panel = await AbrirAsync();
            await panel.Find("textarea.asistente-textarea").InputAsync("¿Qué formación hace falta?");

            _tenantEfectivo.TenantId = volverAlOrigen ? TenantB : TenantA;
            await panel.Find("button.asistente-boton-enviar").ClickAsync();

            var aviso = panel.Find(".asistente-mensaje-error").TextContent;
            aviso.Should().StartWith(inicioAviso);
            if (volverAlOrigen)
                aviso.Should().NotContain("Empresa gestionada");
            _mediador.De<PreguntarAlAsistenteQuery>().Should().BeEmpty();
            panel.WaitForAssertion(() => panel.Find(".vega-chip").TextContent.Should()
                .Contain(volverAlOrigen ? "Industrias Norte" : "Hotel Mirador"));
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public async Task Nueva_conversacion_vacia_el_hilo_y_la_conversacion_sobrevive_a_volver_a_montar_el_panel()
    {
        Configurar(anthropic: true, agenteReal: false);
        GuionDeEmpresa();
        _mediador.Guion[typeof(PreguntarAlAsistenteQuery)] = _ => Result.Exito("Respuesta normativa.");
        var panel = await AbrirAsync();
        await EnviarAsync(panel, "¿Qué es un plan de seguridad?");
        panel.FindAll(".vega-u").Should().ContainSingle();

        // Otra pantalla del mismo circuito: el hilo vive en AsistenteIaService, no en el componente.
        var otra = Render<AsistenteIa>(p => p.Add(c => c.PantallaCompleta, true));
        otra.WaitForAssertion(() => otra.FindAll(".vega-u").Should().ContainSingle());

        await otra.Find(".vega-nueva").ClickAsync();
        otra.FindAll(".vega-u").Should().BeEmpty();
        otra.FindAll(".vega-bienvenida").Should().ContainSingle();
    }

    // ---- Tenant efectivo: la conversación no cruza de Tenant -------------------------------

    [Fact]
    public async Task Si_el_Tenant_efectivo_cambia_en_el_circuito_no_se_reenvia_nada_del_anterior_al_proveedor()
    {
        Configurar(anthropic: true, agenteReal: false);
        GuionDeEmpresa();
        _mediador.Guion[typeof(PreguntarAlAsistenteQuery)] = _ => Result.Exito("Respuesta con datos del primer Tenant.");
        var panel = await AbrirAsync();
        await EnviarAsync(panel, "¿Qué le falta a la primera?");
        panel.FindAll(".vega-u").Should().ContainSingle();

        // El texto se escribe con el primer Tenant; entre la última tecla y el envío, la
        // revalidación del circuito revoca la delegación y el Tenant efectivo pasa a ser otro
        // sin recargar la página (sin un pintado de por medio: lo que prueba es la guarda del envío).
        await panel.Find("textarea.asistente-textarea").InputAsync("¿Y la siguiente?");
        _tenantEfectivo.TenantId = TenantB;
        await panel.Find("button.asistente-boton-enviar").ClickAsync();

        _mediador.De<PreguntarAlAsistenteQuery>().Should().ContainSingle("con el Tenant cambiado no sale ningún envío");
        panel.FindAll(".vega-u, .vega-a").Should().BeEmpty("el hilo del Tenant anterior ya no se enseña");
        panel.Markup.Should().NotContain("la primera?").And.NotContain("Respuesta con datos del primer Tenant.");
        panel.Find(".asistente-mensaje-error").TextContent.Should().Contain("Ahora estás trabajando en tu organización");
        panel.WaitForAssertion(() => panel.Find(".vega-chip").TextContent.Should().Contain("Industrias Norte"));

        // El texto sigue en la caja; al enviarlo de nuevo, al proveedor solo llega lo del Tenant nuevo.
        await panel.Find("button.asistente-boton-enviar").ClickAsync();

        _mediador.De<PreguntarAlAsistenteQuery>().Should().HaveCount(2);
        _mediador.De<PreguntarAlAsistenteQuery>().Last().Historial.Should().ContainSingle()
            .Which.Should().Be(new MensajeChatDto(RolMensajeChat.Usuario, "¿Y la siguiente?"));
    }

    [Fact]
    public async Task Si_el_Tenant_efectivo_cambia_el_plan_anterior_deja_de_pintarse_y_Enter_no_lo_confirma()
    {
        Configurar(anthropic: true, agenteReal: true);
        GuionDeAgente(PlanConfirmable());
        var panel = await AbrirAsync();
        await EnviarAsync(panel, "reclama la documentación a Montajes Ebro");
        panel.FindAll(".plan").Should().ContainSingle();

        _tenantEfectivo.TenantId = TenantB;
        await panel.InvokeAsync(() => Services.GetRequiredService<AsistenteIaService>().Notificar());

        panel.WaitForAssertion(() => panel.FindAll(".plan, .vega-u").Should().BeEmpty());
        await panel.Find("textarea.asistente-textarea").KeyDownAsync(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Enter" });
        _mediador.De<ConfirmarPlanTareaAsistenteCommand>().Should().BeEmpty();
    }

    /// <summary>
    /// La fuga: la lista de borradores vive en el componente, no en la conversación del
    /// circuito, y enseña el texto en claro de cada orden. Leída con un Tenant efectivo, seguía
    /// en pantalla (y se podía descartar) cuando el Tenant efectivo pasaba a ser otro.
    /// </summary>
    [Fact]
    public async Task Si_el_Tenant_efectivo_cambia_los_borradores_del_anterior_dejan_de_verse()
    {
        Configurar(anthropic: true, agenteReal: true);
        GuionDeAgente(PlanConfirmable());
        var borradorDeA = new ResumenTareaAsistenteDto(TareaId, EstadoTareaAsistente.PlanEnBorrador, "alta del centro de Hotel Mirador", DateTime.UtcNow);
        _mediador.Guion[typeof(ListarTareasAsistenteQuery)] = _ => Result.Exito<IReadOnlyList<ResumenTareaAsistenteDto>>([borradorDeA]);
        var panel = await AbrirAsync();
        await panel.Find("button[aria-label='Borradores y conversaciones anteriores']").ClickAsync();
        panel.Find(".asistente-borrador-texto").TextContent.Should().Be("alta del centro de Hotel Mirador");

        _tenantEfectivo.TenantId = TenantB;
        await panel.InvokeAsync(() => Services.GetRequiredService<AsistenteIaService>().Notificar());

        panel.WaitForAssertion(() => panel.Markup.Should().NotContain("alta del centro de Hotel Mirador"));
        panel.FindAll(".asistente-borrador-descartar").Should().BeEmpty();
        _mediador.De<DescartarTareaAsistenteCommand>().Should().BeEmpty();
    }

    /// <summary>Sensibilidad del anterior: con el mismo Tenant efectivo, la lista se sigue viendo tras el mismo aviso.</summary>
    [Fact]
    public async Task Con_el_mismo_Tenant_efectivo_los_borradores_siguen_a_la_vista()
    {
        Configurar(anthropic: true, agenteReal: true);
        GuionDeAgente(PlanConfirmable());
        var borradorDeA = new ResumenTareaAsistenteDto(TareaId, EstadoTareaAsistente.PlanEnBorrador, "alta del centro de Hotel Mirador", DateTime.UtcNow);
        _mediador.Guion[typeof(ListarTareasAsistenteQuery)] = _ => Result.Exito<IReadOnlyList<ResumenTareaAsistenteDto>>([borradorDeA]);
        var panel = await AbrirAsync();
        await panel.Find("button[aria-label='Borradores y conversaciones anteriores']").ClickAsync();

        await panel.InvokeAsync(() => Services.GetRequiredService<AsistenteIaService>().Notificar());

        panel.WaitForAssertion(() => panel.Find(".asistente-borrador-texto").TextContent.Should().Be("alta del centro de Hotel Mirador"));
    }

    /// <summary>
    /// El panel del layout y la pantalla completa comparten la conversación: el aviso de
    /// cambio de Tenant del servicio solo llega a la primera instancia que pregunta. La otra
    /// tiene que darse cuenta por su cuenta de que lo suyo se leyó con otro Tenant.
    /// </summary>
    [Fact]
    public async Task Si_otra_instancia_se_entera_antes_del_cambio_de_Tenant_el_panel_tampoco_ensena_los_borradores()
    {
        Configurar(anthropic: true, agenteReal: true);
        GuionDeAgente(PlanConfirmable());
        var borradorDeA = new ResumenTareaAsistenteDto(TareaId, EstadoTareaAsistente.PlanEnBorrador, "alta del centro de Hotel Mirador", DateTime.UtcNow);
        _mediador.Guion[typeof(ListarTareasAsistenteQuery)] = _ => Result.Exito<IReadOnlyList<ResumenTareaAsistenteDto>>([borradorDeA]);
        var panel = await AbrirAsync();
        await panel.Find("button[aria-label='Borradores y conversaciones anteriores']").ClickAsync();
        panel.Find(".asistente-borrador-texto").TextContent.Should().Be("alta del centro de Hotel Mirador");

        _tenantEfectivo.TenantId = TenantB;
        var pantalla = Render<AsistenteIa>(p => p.Add(c => c.PantallaCompleta, true));
        pantalla.WaitForAssertion(() => pantalla.Find(".vega-chip").TextContent.Should().Contain("Industrias Norte"));
        await panel.InvokeAsync(() => Services.GetRequiredService<AsistenteIaService>().Notificar());

        panel.WaitForAssertion(() => panel.Markup.Should().NotContain("alta del centro de Hotel Mirador"));
    }

    /// <summary>Una lista de borradores que vuelve cuando el Tenant efectivo ya es otro no se pinta.</summary>
    [Fact]
    public async Task Los_borradores_que_vuelven_con_otro_Tenant_efectivo_no_se_pintan()
    {
        Configurar(anthropic: true, agenteReal: true);
        GuionDeAgente(PlanConfirmable());
        var borradorDeA = new ResumenTareaAsistenteDto(TareaId, EstadoTareaAsistente.PlanEnBorrador, "alta del centro de Hotel Mirador", DateTime.UtcNow);
        _mediador.Guion[typeof(ListarTareasAsistenteQuery)] = _ =>
        {
            // La revalidación retira la Empresa gestionada mientras la lista viaja, y algo repinta Vega.
            _tenantEfectivo.TenantId = TenantB;
            Services.GetRequiredService<AsistenteIaService>().AsegurarTenant(TenantB);
            return Result.Exito<IReadOnlyList<ResumenTareaAsistenteDto>>([borradorDeA]);
        };
        var panel = await AbrirAsync();

        await panel.Find("button[aria-label='Borradores y conversaciones anteriores']").ClickAsync();

        panel.Markup.Should().NotContain("alta del centro de Hotel Mirador");
        panel.FindAll(".asistente-borrador-descartar").Should().BeEmpty();
    }

    /// <summary>Una respuesta de la Consulta PRL que vuelve cuando el Tenant efectivo ya es otro no entra en el hilo nuevo.</summary>
    [Fact]
    public async Task La_respuesta_que_vuelve_con_otro_Tenant_efectivo_no_entra_en_el_hilo_nuevo()
    {
        Configurar(anthropic: true, agenteReal: false);
        GuionDeEmpresa();
        _mediador.Guion[typeof(PreguntarAlAsistenteQuery)] = _ =>
        {
            _tenantEfectivo.TenantId = TenantB;
            Services.GetRequiredService<AsistenteIaService>().AsegurarTenant(TenantB);
            return Result.Exito("Respuesta con datos del primer Tenant.");
        };
        var panel = await AbrirAsync();

        await EnviarAsync(panel, "¿Qué le falta a la primera?");

        panel.Markup.Should().NotContain("Respuesta con datos del primer Tenant.");
        Services.GetRequiredService<AsistenteIaService>().Historial.Should().BeEmpty();
    }

    // ---- Teclado, foco y borrador ------------------------------------------------------------

    [Fact]
    public async Task Sin_ningun_proveedor_configurado_ni_Ctrl_I_ni_el_estado_abren_Vega()
    {
        Configurar(anthropic: false, agenteReal: false);
        var panel = Render<AsistenteIa>();

        await panel.InvokeAsync(() => panel.Instance.AlternarDesdeJs());
        Services.GetRequiredService<AsistenteIaService>().Abierto.Should().BeFalse("Ctrl+I no hace nada sin proveedor");

        await panel.InvokeAsync(() => Services.GetRequiredService<AsistenteIaService>().Abrir());
        panel.FindAll("aside.vega-panel").Should().BeEmpty();
        JSInterop.VerifyNotInvoke("registrarAtajo");
    }

    [Fact]
    public async Task Al_reabrir_Vega_el_borrador_que_quedo_se_ve_en_la_caja()
    {
        Configurar(anthropic: true, agenteReal: false);
        GuionDeEmpresa();
        var panel = await AbrirAsync();
        await panel.Find("textarea.asistente-textarea").InputAsync("borrador a medias");
        var servicio = Services.GetRequiredService<AsistenteIaService>();

        await panel.InvokeAsync(servicio.Plegar);
        panel.WaitForAssertion(() => panel.FindAll("aside.vega-panel").Should().BeEmpty());
        await panel.InvokeAsync(servicio.Abrir);

        panel.WaitForAssertion(() =>
        {
            var campo = panel.Find("textarea.asistente-textarea");
            (campo.GetAttribute("value") ?? campo.TextContent).Should().Be("borrador a medias",
                "Enter enviaría ese texto: tiene que verse en la caja");
        });
    }

    [Fact]
    public async Task Esc_con_el_foco_en_Confirmar_tambien_pliega_Vega_y_no_confirma()
    {
        Configurar(anthropic: true, agenteReal: true);
        GuionDeAgente(PlanConfirmable());
        var panel = await AbrirAsync();
        await EnviarAsync(panel, "reclama la documentación a Montajes Ebro");

        await panel.Find(".plan-confirmar").KeyDownAsync(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Escape" });

        panel.WaitForAssertion(() => panel.FindAll("aside.vega-panel").Should().BeEmpty());
        _mediador.De<ConfirmarPlanTareaAsistenteCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Un_plan_viejo_no_roba_el_foco_al_volver_a_montar_el_panel()
    {
        Configurar(anthropic: true, agenteReal: true);
        GuionDeAgente(PlanConfirmable());
        var panel = await AbrirAsync();
        await EnviarAsync(panel, "reclama la documentación a Montajes Ebro");
        var foco = JSInterop.Invocations["enfocarSiEstaLibre"].Where(i => Equals(i.Arguments[1], true)).Should().ContainSingle().Subject;
        foco.Arguments[0].Should().BeOfType<Microsoft.AspNetCore.Components.ElementReference>().Which.Id
            .Should().Be(panel.Find(".plan-acciones .plan-confirmar").GetAttribute("blazor:elementreference"), "el foco del plan va a Confirmar");

        var servicio = Services.GetRequiredService<AsistenteIaService>();
        await panel.InvokeAsync(servicio.Plegar);
        panel.WaitForAssertion(() => panel.FindAll("aside.vega-panel").Should().BeEmpty());
        await panel.InvokeAsync(servicio.Abrir);
        panel.WaitForAssertion(() => panel.FindAll(".plan").Should().ContainSingle());

        JSInterop.Invocations["enfocarSiEstaLibre"].Count(i => Equals(i.Arguments[1], true)).Should().Be(1);
    }
}
