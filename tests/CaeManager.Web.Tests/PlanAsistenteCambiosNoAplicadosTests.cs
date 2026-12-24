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
using MediatR;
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

    private IRenderedComponent<AsistenteIa> ConPlan()
    {
        var panel = Render<AsistenteIa>();
        panel.InvokeAsync(() => Services.GetRequiredService<AsistenteIaService>().Abrir());
        panel.WaitForElement("textarea.asistente-textarea").Input("da de alta un Centro");
        panel.Find("button.asistente-boton-enviar").Click();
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
    public void Un_cambio_admitido_no_recrea_ningun_control_ni_avisa()
    {
        var panel = ConPlan();
        var antes = Claves(panel);

        panel.Find(Selector(TiposDatoPlan.CampoNombre)).Change("Planta Sagunto");

        panel.WaitForAssertion(() => panel.Find(Selector(TiposDatoPlan.CampoNombre)).GetAttribute("value").Should().Be("Planta Sagunto"));
        Claves(panel).Should().Be(antes);
        panel.Markup.Should().NotContain(Aviso);
    }

    [Fact]
    public void Un_dato_que_el_servidor_no_admite_se_recrea_y_los_demas_no()
    {
        _mediador.Guion[typeof(CompletarPlanTareaAsistenteCommand)] =
            _ => Result.Fallo<PlanCompletadoDto>(Error.Crear("Prueba.Rechazo", "Ese nombre no vale."));
        var panel = ConPlan();
        var antes = Claves(panel);

        panel.Find(Selector(TiposDatoPlan.CampoNombre)).Change("Planta Sagunto");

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
    public void Un_Tenant_que_el_motor_no_propone_recrea_el_desplegable_y_no_los_datos(bool fallo)
    {
        var panel = ConPlan();
        var antes = Claves(panel);
        _mediador.Guion[typeof(ProponerPlanDeTareaAsistenteCommand)] = _ => fallo
            ? Result.Fallo<PlanPropuestoDto>(Error.Crear("Prueba.Rechazo", "Ese Tenant no vale."))
            : Result.Exito(new PlanPropuestoDto(SituacionPlan.NoEntendido, null, 0, [], null, false, null));

        panel.Find(Selector(VistaPlanAsistente.ControlTenant)).Change(B.TenantId.ToString());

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
        var panel = ConPlan();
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
}
