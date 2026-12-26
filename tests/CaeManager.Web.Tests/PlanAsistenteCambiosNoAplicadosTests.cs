using System.Reflection;
using Bunit;
using CaeManager.Application.AsistenteIa.Candidatos;
using CaeManager.Application.AsistenteIa.Edicion;
using CaeManager.Application.AsistenteIa.Ordenes;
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
using FluentAssertions.Execution;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Tests;

/// <summary>
/// Lo que se ve en el plan es lo que se ejecuta: el control cuyo cambio no entra en el plan (porque el servidor no lo
/// admite o porque llegó con otra operación en curso) se vuelve a crear con lo que el plan tiene, y solo ese.
/// </summary>
public class PlanAsistenteCambiosNoAplicadosTests : BunitContext
{
    private sealed class Mediador : IMediator
    {
        public List<object> Recibidos { get; } = [];

        public Dictionary<Type, Func<object, object>> Guion { get; } = [];

        /// <summary>Las peticiones de este tipo esperan a que termine: dejan una operación en curso.</summary>
        public (Type Tipo, Task Espera)? Retener { get; set; }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Recibidos.Add(request);
            if (Retener is { } retener && retener.Tipo == request.GetType())
                await retener.Espera;
            return (TResponse)Guion[request.GetType()](request);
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

    private const string Aviso = "Un cambio no se ha aplicado porque Vega estaba terminando la operación anterior.";
    private const string Direccion = "direccion";

    private static readonly TenantDeCarteraDto A = new(Guid.NewGuid(), "Hotel Mirador", EsOrigen: true);
    private static readonly TenantDeCarteraDto B = new(Guid.NewGuid(), "Industrias Norte", EsOrigen: false);
    private static readonly Guid TareaId = Guid.NewGuid();

    private readonly Mediador _mediador = new();

    public PlanAsistenteCambiosNoAplicadosTests()
    {
        Services.AddLocalization();
        Services.AddSingleton<IActorAuditoria>(new ActorDeVegaDePrueba());
        Services.AddScoped<AsistenteIaService>();
        Services.AddScoped<DisponibilidadAsistente>();
        Services.AddSingleton<IOptions<AnthropicOptions>>(Options.Create(new AnthropicOptions { ApiKey = "sk-ant-de-prueba", AgenteActivo = true }));
        Services.AddSingleton<IMediator>(_mediador);
        Services.AddSingleton<ISanitizadorHtmlService, GanssSanitizadorHtmlService>();
        Services.AddSingleton<IClienteActivoSeleccionado>(new SeleccionEmpresaGestionadaDePrueba(A.TenantId));
        Services.AddSingleton<ITenantActual>(new TenantEfectivoDePrueba(A.TenantId));
        Services.AddSingleton<ICurrentUserService>(new UsuarioDeVegaDePrueba(A.TenantId));
        AddAuthorization().SetAuthorized("laura.perez@consultora.es");
        JSInterop.Mode = JSRuntimeMode.Loose;

        _mediador.Guion[typeof(ObtenerClientesAutorizadosQuery)] = _ => (IReadOnlyList<ClienteAutorizadoDto>)
            [new ClienteAutorizadoDto(A.TenantId, A.Nombre, EsOrigen: true)];
        _mediador.Guion[typeof(CrearTareaAsistenteCommand)] = _ => Result.Exito(TareaId);
        _mediador.Guion[typeof(ProponerPlanDeTareaAsistenteCommand)] = _ => Result.Exito(Plan());
        _mediador.Guion[typeof(ObtenerCandidatosAsistenteQuery)] =
            _ => new CandidatosAsistenteDto([A, B], new Dictionary<string, IReadOnlyList<CandidatoSelladoDto>>());
        _mediador.Guion[typeof(GuardarPlanTareaAsistenteCommand)] = _ => Result.Exito();
        _mediador.Guion[typeof(ObtenerTareaAsistenteQuery)] = _ => Result.Exito(new TareaAsistenteDto(
            TareaId, Guid.NewGuid(), EstadoTareaAsistente.PlanListo, DateTime.UtcNow, DateTime.UtcNow, null, [], []));
        _mediador.Guion[typeof(ObtenerOpcionesPlanAsistenteQuery)] = _ =>
            new OpcionesPlanAsistenteDto(A, new Dictionary<string, IReadOnlyList<OpcionDatoPlanDto>>(StringComparer.Ordinal));
        _mediador.Guion[typeof(CompletarPlanTareaAsistenteCommand)] = p => Result.Exito(new PlanCompletadoDto(
            Plan(((CompletarPlanTareaAsistenteCommand)p).Valores), Guid.NewGuid()));
        _mediador.Guion[typeof(ConfirmarPlanTareaAsistenteCommand)] = _ => Result.Exito();
        _mediador.Guion[typeof(EjecutarPlanTareaAsistenteCommand)] = _ => Result.Exito(new EjecucionPlanAsistenteDto(false, []));
    }

    /// <summary>Un alta de Centro editable en el Tenant de la pantalla, con los datos de selección ya resueltos.</summary>
    private static PlanPropuestoDto Plan(IReadOnlyList<ValorDatoPlanDto>? valores = null) => new(
        SituacionPlan.Propuesto, CatalogoOrdenesAsistente.AltaCentro, 90,
        CatalogoOrdenesAsistente.PorId(CatalogoOrdenesAsistente.AltaCentro)!.Campos
            .Select(c => new DatoPropuestoDto(c.Nombre, c.Descripcion, c.Obligatorio, null, null, null, 0, null)
            {
                Valor = valores?.FirstOrDefault(v => v.Campo == c.Nombre)
                    ?? (c.Nombre is TiposDatoPlan.CampoNombre or Direccion ? new ValorDatoPlanDto(c.Nombre, Texto: $"{c.Nombre} del plan") : null),
            })
            .ToList(),
        new TenantDestinoDto(SituacionTenantDestino.Unico, A, [], "El Tenant abierto."), Ejecutable: true, Limitacion: null);

    /// <summary>El plan que vuelve al elegir <see cref="B"/>, que no es el Tenant de la pantalla.</summary>
    private static PlanPropuestoDto PlanEnB() => Plan() with
    {
        Destino = new TenantDestinoDto(SituacionTenantDestino.Unico, B, [], "El Tenant elegido."),
        DestinoEsLaPantalla = false,
    };

    /// <summary>Todos los datos completos: el plan se puede confirmar en el Tenant de la pantalla.</summary>
    private static PlanPropuestoDto Confirmable(PlanPropuestoDto plan) => plan with
    {
        Datos = plan.Datos.Select(d => d with { CandidatoId = Guid.NewGuid(), Nombre = $"{d.Campo} resuelto" }).ToList(),
    };

    private void GuionConfirmable()
    {
        _mediador.Guion[typeof(ProponerPlanDeTareaAsistenteCommand)] = p =>
            Result.Exito(Confirmable(((ProponerPlanDeTareaAsistenteCommand)p).TenantElegido == B.TenantId ? PlanEnB() : Plan()));
        _mediador.Guion[typeof(CompletarPlanTareaAsistenteCommand)] = p => Result.Exito(new PlanCompletadoDto(
            Confirmable(Plan(((CompletarPlanTareaAsistenteCommand)p).Valores)), Guid.NewGuid()));
        _mediador.Guion[typeof(DescartarTareaAsistenteCommand)] = _ => Result.Exito();
    }

    /// <summary>Se pasa del panel a /asistente: el panel sigue vivo en el layout y las dos instancias comparten el plan.</summary>
    private IRenderedComponent<AsistenteIa> AbrirPantallaCompleta()
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo("asistente");
        return Render<AsistenteIa>(p => p.Add(c => c.PantallaCompleta, true));
    }

    private static Task Pedir(IRenderedComponent<AsistenteIa> instancia, Type operacion)
    {
        var plan = instancia.FindComponent<PlanAsistente>().Instance;
        return instancia.InvokeAsync(() =>
            operacion == typeof(ProponerPlanDeTareaAsistenteCommand) ? plan.OnElegirTenant.InvokeAsync(B.TenantId)
            : operacion == typeof(CompletarPlanTareaAsistenteCommand) ? plan.OnCambiarDato.InvokeAsync(new ValorDatoPlanDto(Direccion, Texto: "Calle Mayor 1"))
            : operacion == typeof(ConfirmarPlanTareaAsistenteCommand) ? plan.OnConfirmar.InvokeAsync()
            : operacion == typeof(EjecutarPlanTareaAsistenteCommand) ? plan.OnReintentar.InvokeAsync()
            : operacion == typeof(DescartarTareaAsistenteCommand) ? plan.OnDescartar.InvokeAsync()
            : throw new ArgumentOutOfRangeException(nameof(operacion)));
    }

    private static string TenantDelChip(IRenderedComponent<AsistenteIa> instancia) => instancia.Find(".plan .plan-chip").TextContent;

    private async Task<IRenderedComponent<AsistenteIa>> ConPlanAsync()
    {
        var panel = Render<AsistenteIa>();
        await panel.InvokeAsync(() => Services.GetRequiredService<AsistenteIaService>().Abrir());
        await panel.WaitForElement("textarea.asistente-textarea").InputAsync("da de alta un Centro");
        await panel.Find("button.asistente-boton-enviar").ClickAsync();
        panel.WaitForElement(Selector(TiposDatoPlan.CampoNombre));
        return panel;
    }

    private static string Selector(string control) => $"#plan-{TareaId:N}-{control}";

    /// <summary>
    /// La clave (<c>@key</c>) del elemento del control: Blazor crea otro elemento cuando cambia y conserva el que hay,
    /// con lo que la persona hubiera puesto en él, cuando no.
    /// </summary>
#pragma warning disable BL0006 // bUnit no expone la clave de un elemento; leer el árbol de renderizado es la única forma de verla.
    private object Clave(IRenderedComponent<AsistenteIa> panel, string control)
    {
        var plan = panel.FindComponent<PlanAsistente>();
        var fotogramas = (ArrayRange<RenderTreeFrame>)typeof(Microsoft.AspNetCore.Components.RenderTree.Renderer)
            .GetMethod("GetCurrentRenderTreeFrames", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(Renderer, [plan.ComponentId])!;
        object? clave = null;
        for (var i = 0; i < fotogramas.Count; i++)
        {
            var fotograma = fotogramas.Array[i];
            if (fotograma is { FrameType: RenderTreeFrameType.Element, ElementKey: { } k }) clave = k;
            if (fotograma is { FrameType: RenderTreeFrameType.Attribute, AttributeName: "id" }
                && Equals(fotograma.AttributeValue, Selector(control)[1..]))
                return clave ?? throw new InvalidOperationException($"El control {control} no tiene clave.");
        }

        throw new InvalidOperationException($"No está el control {control}.");
    }
#pragma warning restore BL0006

    private (object Nombre, object Direccion, object Tenant) Claves(IRenderedComponent<AsistenteIa> panel) =>
        (Clave(panel, TiposDatoPlan.CampoNombre), Clave(panel, Direccion), Clave(panel, VistaPlanAsistente.ControlTenant));

    [Fact]
    public async Task Un_cambio_admitido_no_recrea_ningun_control_ni_avisa()
    {
        var panel = await ConPlanAsync();
        var antes = Claves(panel);

        await panel.Find(Selector(TiposDatoPlan.CampoNombre)).ChangeAsync("Planta Sagunto");

        panel.WaitForAssertion(() => panel.Find(Selector(TiposDatoPlan.CampoNombre)).GetAttribute("value").Should().Be("Planta Sagunto"));
        Claves(panel).Should().Be(antes);
        panel.Markup.Should().NotContain(Aviso);
    }

    [Fact]
    public async Task Un_dato_que_el_servidor_no_admite_se_recrea_y_los_demas_no()
    {
        _mediador.Guion[typeof(CompletarPlanTareaAsistenteCommand)] =
            _ => Result.Fallo<PlanCompletadoDto>(Error.Crear("Prueba.Rechazo", "Ese nombre no vale."));
        var panel = await ConPlanAsync();
        var antes = Claves(panel);

        await panel.Find(Selector(TiposDatoPlan.CampoNombre)).ChangeAsync("Planta Sagunto");

        panel.WaitForAssertion(() => panel.Markup.Should().Contain("Ese nombre no vale."));
        var despues = Claves(panel);
        despues.Nombre.Should().NotBe(antes.Nombre);
        despues.Direccion.Should().Be(antes.Direccion);
        despues.Tenant.Should().Be(antes.Tenant);
        panel.Find(Selector(TiposDatoPlan.CampoNombre)).GetAttribute("value").Should().Be("nombre del plan");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_Tenant_que_el_motor_no_propone_recrea_el_desplegable_y_no_los_datos(bool fallo)
    {
        var panel = await ConPlanAsync();
        var antes = Claves(panel);
        _mediador.Guion[typeof(ProponerPlanDeTareaAsistenteCommand)] = _ => fallo
            ? Result.Fallo<PlanPropuestoDto>(Error.Crear("Prueba.Rechazo", "Ese Tenant no vale."))
            : Result.Exito(new PlanPropuestoDto(SituacionPlan.NoEntendido, null, 0, [], null, false, null));

        await panel.Find(Selector(VistaPlanAsistente.ControlTenant)).ChangeAsync(B.TenantId.ToString());

        panel.WaitForAssertion(() => panel.Markup.Should().Contain(fallo ? "Ese Tenant no vale." : "No he reconocido una gestión"));
        var despues = Claves(panel);
        despues.Tenant.Should().NotBe(antes.Tenant);
        despues.Nombre.Should().Be(antes.Nombre);
        despues.Direccion.Should().Be(antes.Direccion);
        panel.Find($"{Selector(VistaPlanAsistente.ControlTenant)} option[selected]").GetAttribute("value").Should().Be(A.TenantId.ToString());
    }

    /// <summary>
    /// El segundo cambio llega por el control (el plan ya sabe que está ocupado) o directo al panel (todavía no se ha
    /// pintado ocupado): por los dos caminos se descarta, se avisa y vuelve solo ese control.
    /// </summary>
    [Theory]
    [InlineData(Direccion, false)]
    [InlineData(Direccion, true)]
    [InlineData(VistaPlanAsistente.ControlTenant, false)]
    [InlineData(VistaPlanAsistente.ControlTenant, true)]
    public async Task Un_cambio_con_otro_en_curso_se_descarta_avisa_y_recrea_solo_su_control(string control, bool directoAlPanel)
    {
        var panel = await ConPlanAsync();
        var antes = Claves(panel);
        var enCurso = new TaskCompletionSource();
        _mediador.Retener = (typeof(CompletarPlanTareaAsistenteCommand), enCurso.Task);
        var primero = panel.Find(Selector(TiposDatoPlan.CampoNombre)).ChangeAsync("Planta Sagunto");
        var recibidos = _mediador.Recibidos.Count;

        if (!directoAlPanel)
            await panel.Find(Selector(control)).ChangeAsync(control == Direccion ? "Calle Mayor 1" : B.TenantId.ToString());
        else if (control == Direccion)
            await panel.InvokeAsync(() => panel.FindComponent<PlanAsistente>().Instance.OnCambiarDato
                .InvokeAsync(new ValorDatoPlanDto(Direccion, Texto: "Calle Mayor 1")));
        else
            await panel.InvokeAsync(() => panel.FindComponent<PlanAsistente>().Instance.OnElegirTenant.InvokeAsync(B.TenantId));

        _mediador.Recibidos.Should().HaveCount(recibidos, "no se encola ni se manda");
        panel.Markup.Should().Contain(Aviso);

        enCurso.SetResult();
        await primero;

        panel.Find(Selector(TiposDatoPlan.CampoNombre)).GetAttribute("value").Should().Be("Planta Sagunto");
        panel.Find(Selector(Direccion)).GetAttribute("value").Should().Be("direccion del plan");
        panel.Find($"{Selector(VistaPlanAsistente.ControlTenant)} option[selected]").GetAttribute("value").Should().Be(A.TenantId.ToString());
        panel.Markup.Should().Contain(Aviso, "terminar la primera operación no borra el aviso de la segunda");
        var despues = Claves(panel);
        despues.Nombre.Should().Be(antes.Nombre);
        if (control == Direccion)
        {
            despues.Direccion.Should().NotBe(antes.Direccion);
            despues.Tenant.Should().Be(antes.Tenant);
        }
        else
        {
            despues.Tenant.Should().NotBe(antes.Tenant);
            despues.Direccion.Should().Be(antes.Direccion);
        }

        _mediador.Retener = null;
        await panel.Find(Selector(Direccion)).ChangeAsync("Calle Mayor 1");
        panel.Markup.Should().NotContain(Aviso, "el cambio siguiente sí se aplica");
    }

    [Fact]
    public async Task Con_el_cambio_de_Tenant_en_camino_en_el_panel_la_pantalla_completa_no_confirma_y_acaba_ensenando_el_Tenant_elegido()
    {
        GuionConfirmable();
        var panel = await ConPlanAsync();
        var enCurso = new TaskCompletionSource();
        _mediador.Retener = (typeof(ProponerPlanDeTareaAsistenteCommand), enCurso.Task);
        var cambio = panel.Find(Selector(VistaPlanAsistente.ControlTenant)).ChangeAsync(B.TenantId.ToString());

        var pantalla = AbrirPantallaCompleta();
        TenantDelChip(pantalla).Should().Contain(A.Nombre);
        var confirmarActivo = pantalla.Find(".plan-confirmar").GetAttribute("aria-disabled") == "false";
        var primeraAccion = pantalla.Find(".plan-confirmar").ClickAsync();
        await pantalla.Find("textarea.asistente-textarea").KeyDownAsync("Enter");
        enCurso.SetResult();
        await primeraAccion;
        await cambio;
        Services.GetRequiredService<NavigationManager>().NavigateTo("centros");
        panel.WaitForElement(".plan");

        using var _ = new AssertionScope();
        confirmarActivo.Should().BeFalse("el plan está cambiando");
        _mediador.Recibidos.OfType<ConfirmarPlanTareaAsistenteCommand>().Should().BeEmpty();
        _mediador.Recibidos.OfType<EjecutarPlanTareaAsistenteCommand>().Should().BeEmpty();
        pantalla.FindAll(".plan-cerrado").Select(c => c.TextContent).Should().BeEmpty("nada se ha ejecutado");
        panel.FindAll(".plan-cerrado").Select(c => c.TextContent).Should().BeEmpty("al volver al panel se ve el mismo plan");
        TenantDelChip(pantalla).Should().Contain(B.Nombre, "la otra instancia se vuelve a pintar al terminar el cambio");
    }

    [Theory]
    [InlineData(typeof(ProponerPlanDeTareaAsistenteCommand))]
    [InlineData(typeof(GuardarPlanTareaAsistenteCommand))]
    [InlineData(typeof(CompletarPlanTareaAsistenteCommand))]
    [InlineData(typeof(ConfirmarPlanTareaAsistenteCommand))]
    [InlineData(typeof(EjecutarPlanTareaAsistenteCommand))]
    [InlineData(typeof(DescartarTareaAsistenteCommand))]
    public async Task Con_una_operacion_en_curso_en_una_instancia_la_otra_no_empieza_ninguna(Type retenida)
    {
        GuionConfirmable();
        var panel = await ConPlanAsync();
        var enCurso = new TaskCompletionSource();
        _mediador.Retener = (retenida, enCurso.Task);
        // Guardar va dentro de elegir Tenant, y la ejecución, dentro de confirmar.
        var primera = Pedir(panel,
            retenida == typeof(GuardarPlanTareaAsistenteCommand) ? typeof(ProponerPlanDeTareaAsistenteCommand)
            : retenida == typeof(EjecutarPlanTareaAsistenteCommand) ? typeof(ConfirmarPlanTareaAsistenteCommand)
            : retenida);
        primera.IsCompleted.Should().BeFalse();
        var pantalla = AbrirPantallaCompleta();
        var recibidos = _mediador.Recibidos.Where(EsOperacion).ToList();

        var intentos = OperacionesDelPlan.Select(o => Pedir(pantalla, o)).ToList();
        _mediador.Recibidos.Where(EsOperacion).Should().Equal(recibidos);

        enCurso.SetResult();
        await primera;
        await Task.WhenAll(intentos);
        var elegido = retenida == typeof(ProponerPlanDeTareaAsistenteCommand) || retenida == typeof(GuardarPlanTareaAsistenteCommand);
        if (retenida != typeof(DescartarTareaAsistenteCommand))
            TenantDelChip(pantalla).Should().Contain(elegido ? B.Nombre : A.Nombre);
    }

    [Fact]
    public async Task Un_plan_confirmado_conserva_el_Tenant_con_el_que_se_ejecuto()
    {
        GuionConfirmable();
        var panel = await ConPlanAsync();
        var pantalla = AbrirPantallaCompleta();
        await Pedir(pantalla, typeof(ConfirmarPlanTareaAsistenteCommand));
        var recibidos = _mediador.Recibidos.Where(EsOperacion).ToList();

        await Pedir(pantalla, typeof(ProponerPlanDeTareaAsistenteCommand));
        await Pedir(pantalla, typeof(CompletarPlanTareaAsistenteCommand));
        await Pedir(pantalla, typeof(DescartarTareaAsistenteCommand));

        _mediador.Recibidos.Where(EsOperacion).Should().Equal(recibidos);
        pantalla.Find(".plan-cerrado .plan-chip").TextContent.Should().Contain(A.Nombre);

        await Pedir(pantalla, typeof(EjecutarPlanTareaAsistenteCommand));
        _mediador.Recibidos.OfType<EjecutarPlanTareaAsistenteCommand>().Should().HaveCount(2, "los pasos pendientes se pueden reintentar");
    }

    [Theory]
    [InlineData(SituacionTenantDestino.Discrepancia)]
    [InlineData(SituacionTenantDestino.Mezcla)]
    public async Task Si_el_plan_no_queda_en_el_Tenant_elegido_el_desplegable_se_recrea_con_el_que_marca_el_plan(SituacionTenantDestino situacion)
    {
        var panel = await ConPlanAsync();
        var antes = Clave(panel, VistaPlanAsistente.ControlTenant);
        _mediador.Guion[typeof(ProponerPlanDeTareaAsistenteCommand)] = _ =>
            Result.Exito(Plan() with { Destino = new TenantDestinoDto(situacion, null, [], "La orden nombra otro Tenant.") });

        await panel.Find(Selector(VistaPlanAsistente.ControlTenant)).ChangeAsync(B.TenantId.ToString());

        Clave(panel, VistaPlanAsistente.ControlTenant).Should().NotBe(antes);
        panel.Find($"{Selector(VistaPlanAsistente.ControlTenant)} option[selected]").GetAttribute("value").Should().Be(A.TenantId.ToString());
    }

    private static readonly Type[] OperacionesDelPlan =
    [
        typeof(ProponerPlanDeTareaAsistenteCommand), typeof(CompletarPlanTareaAsistenteCommand),
        typeof(ConfirmarPlanTareaAsistenteCommand), typeof(EjecutarPlanTareaAsistenteCommand), typeof(DescartarTareaAsistenteCommand),
    ];

    private static bool EsOperacion(object peticion) => OperacionesDelPlan.Contains(peticion.GetType());
}
