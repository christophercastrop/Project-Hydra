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
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Tests;

public class AsistenteIaConversacionTests : BunitContext
{
    private const string Texto = "Preparar la visita";
    private readonly Guid _tenant = Guid.NewGuid();
    private ResumenTareaAsistenteDto _borrador = new(
        Guid.NewGuid(), EstadoTareaAsistente.PlanListo, Texto, DateTime.UtcNow, Guid.NewGuid());
    private Task<Result> _descarte = Task.FromResult(Result.Exito());
    private readonly AsistenteIaService _servicio = new();
    private readonly MediadorPorFuncion _mediador;
    private readonly BunitJSModuleInterop _modulo;
    private readonly TaskCompletionSource<Result<string>> _respuesta = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Result<PlanPropuestoDto>> _propuesta = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public AsistenteIaConversacionTests()
    {
        _mediador = new MediadorPorFuncion(Responder);
        Services.AddLocalization();
        Services.AddSingleton<IActorAuditoria>(new ActorDeVegaDePrueba());
        Services.AddSingleton(_servicio);
        Services.AddSingleton<IMediator>(_mediador);
        Services.AddSingleton<ISanitizadorHtmlService, GanssSanitizadorHtmlService>();
        Services.AddSingleton<IClienteActivoSeleccionado>(new SeleccionEmpresaGestionadaDePrueba(_tenant));
        Services.AddSingleton<ITenantActual>(new TenantEfectivoDePrueba(_tenant));
        Services.AddSingleton<ICurrentUserService>(new UsuarioDeVegaDePrueba(_tenant));
        Services.AddSingleton<IOptions<AnthropicOptions>>(Options.Create(new AnthropicOptions
        {
            ApiKey = "prueba",
            AgenteActivo = true,
        }));
        Services.AddScoped<DisponibilidadAsistente>();
        AddAuthorization().SetAuthorized("persona@example.org");
        JSInterop.Mode = JSRuntimeMode.Loose;
        _modulo = JSInterop.SetupModule("./js/vega.js");
        _modulo.Mode = JSRuntimeMode.Loose;
    }

    private TenantDeCarteraDto Destino => new(_tenant, "Organización de prueba", true);

    private object Responder(object peticion) => peticion switch
    {
        ObtenerClientesAutorizadosQuery => new[] { new ClienteAutorizadoDto(_tenant, Destino.Nombre, EsOrigen: true) },
        PreguntarAlAsistenteQuery => _respuesta.Task,
        CrearTareaAsistenteCommand => Result.Exito(_borrador.Id),
        ProponerPlanDeTareaAsistenteCommand => _propuesta.Task,
        ObtenerCandidatosAsistenteQuery => new CandidatosAsistenteDto([Destino], new Dictionary<string, IReadOnlyList<CandidatoSelladoDto>>()),
        GuardarPlanTareaAsistenteCommand => Result.Exito(),
        DescartarTareaAsistenteCommand => _descarte,
        ObtenerTareaAsistenteQuery => Result.Exito(new TareaAsistenteDto(
            _borrador.Id, _borrador.Version, _borrador.Estado, DateTime.UtcNow, DateTime.UtcNow, null, [], [])),
        ObtenerOpcionesPlanAsistenteQuery => OpcionesPlanAsistenteDto.Vacias,
        ListarTareasAsistenteQuery => Result.Exito<IReadOnlyList<ResumenTareaAsistenteDto>>([_borrador]),
        _ => throw new InvalidOperationException(peticion.GetType().Name),
    };

    private void LiberarRespuestas()
    {
        _respuesta.SetResult(Result.Exito("Respuesta anterior"));
        _propuesta.SetResult(Result.Exito(new PlanPropuestoDto(
            SituacionPlan.Propuesto, CatalogoOrdenesAsistente.VisitaPuntualACentro, 90, [],
            new TenantDestinoDto(SituacionTenantDestino.Unico, Destino, [], "Destino de prueba"), true, null)));
    }

    private IRenderedComponent<AsistenteIa> Abrir() =>
        Render<AsistenteIa>(p => p.Add(c => c.PantallaCompleta, true));

    private static Task Enviar(IRenderedComponent<AsistenteIa> panel, bool operativo)
    {
        panel.FindAll(".asistente-modo")[operativo ? 0 : 1].Click();
        panel.Find("textarea.asistente-textarea").Input(Texto);
        return panel.Find("button.asistente-boton-enviar").ClickAsync(new MouseEventArgs());
    }

    [Fact]
    public async Task Descartar_desde_la_lista_envia_la_version_del_borrador_mostrado()
    {
        var panel = Abrir();
        panel.Find("button.vega-icono-boton[aria-pressed]").Click();
        await panel.Find(".asistente-borrador-descartar").ClickAsync(new MouseEventArgs());

        var descarte = _mediador.Enviadas.OfType<DescartarTareaAsistenteCommand>().Should().ContainSingle().Which;
        descarte.TareaId.Should().Be(_borrador.Id);
        descarte.VersionVista.Should().Be(_borrador.Version);
    }

    [Theory]
    [InlineData("es-ES", "El borrador ha cambiado.")]
    [InlineData("ca-ES", "L’esborrany ha canviat.")]
    public async Task El_conflicto_de_descarte_recarga_la_version_y_avisa_en_el_idioma_actual(string idioma, string aviso)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            var panel = Abrir();
            panel.Find("button.vega-icono-boton[aria-pressed]").Click();
            _borrador = _borrador with { Version = Guid.NewGuid(), PrimerTextoOriginal = "Visita actualizada" };
            _descarte = Task.FromResult(Result.Fallo(ConcurrenciaOptimista.Conflicto("esta tarea del asistente")));
            await panel.Find(".asistente-borrador-descartar").ClickAsync(new MouseEventArgs());

            panel.Find(".asistente-borrador-texto").TextContent.Should().Be(_borrador.PrimerTextoOriginal);
            panel.Find("[role=alert]").TextContent.Should().StartWith(aviso);
            _descarte = Task.FromResult(Result.Exito());
            await panel.Find(".asistente-borrador-descartar").ClickAsync(new MouseEventArgs());
            var descartes = _mediador.Enviadas.OfType<DescartarTareaAsistenteCommand>().ToList();
            descartes.Should().HaveCount(2);
            descartes[1].VersionVista.Should().Be(_borrador.Version);
        }
        finally { CultureInfo.CurrentUICulture = anterior; }
    }

    [Fact]
    public async Task Descartar_desde_borradores_cierra_solo_el_plan_de_esa_tarea_en_el_hilo()
    {
        LiberarRespuestas();
        var panel = Abrir();
        await Enviar(panel, operativo: true);
        _borrador = _borrador with { Id = Guid.NewGuid(), Version = Guid.NewGuid() };
        await Enviar(panel, operativo: true);
        panel.FindAll(".plan-descartar").Should().HaveCount(2);

        const string lista = "button.vega-icono-boton[aria-pressed]";
        panel.Find(lista).Click();
        await panel.Find(".asistente-borrador-descartar").ClickAsync(new MouseEventArgs());
        panel.Find(lista).Click();

        panel.FindAll(".plan-anulado").Should().ContainSingle();
        panel.FindAll(".plan-descartar").Should().ContainSingle();
        _servicio.Hilo.Single(e => e.Plan?.TareaId == _borrador.Id).Plan!.Estado.Should().Be(EstadoVistaPlan.Descartado);
    }

    [Theory]
    [InlineData("es-ES", "El plan ha cambiado.")]
    [InlineData("ca-ES", "El pla ha canviat.")]
    public async Task El_conflicto_al_descartar_el_plan_se_muestra_en_el_idioma_actual(string idioma, string aviso)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            LiberarRespuestas();
            var panel = Abrir();
            await Enviar(panel, operativo: true);
            _descarte = Task.FromResult(Result.Fallo(ConcurrenciaOptimista.Conflicto("esta tarea del asistente")));
            await panel.Find(".plan-descartar").ClickAsync(new MouseEventArgs());

            panel.FindAll(".plan [role=alert]").Should().Contain(a => a.TextContent.StartsWith(aviso, StringComparison.Ordinal));
            panel.FindAll(".plan-anulado").Should().BeEmpty();
        }
        finally { CultureInfo.CurrentUICulture = anterior; }
    }

    [Fact]
    public async Task Nueva_conversacion_desde_borradores_solo_envia_el_texto_nuevo()
    {
        LiberarRespuestas();
        var panel = Abrir();
        panel.FindAll(".asistente-modo")[1].Click();
        panel.Find("textarea.asistente-textarea").Input(Texto);
        panel.Find("button.vega-icono-boton[aria-pressed]").Click();
        panel.Find(".vega-nueva").Click();

        var campo = panel.Find("textarea.asistente-textarea");
        campo.GetAttribute("value").Should().BeNullOrEmpty();
        var peticiones = _mediador.Enviadas.Count;
        await campo.KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        _mediador.Enviadas.Count.Should().Be(peticiones);

        const string nueva = "¿Qué documentos necesito?";
        campo.Input(nueva);
        await campo.KeyDownAsync(new KeyboardEventArgs { Key = "Enter" });
        _mediador.Enviadas.OfType<PreguntarAlAsistenteQuery>().Should().ContainSingle()
            .Which.Historial.Single().Texto.Should().Be(nueva);
    }

    [Fact]
    public async Task Nueva_conversacion_en_pantalla_completa_cierra_la_lista_pendiente_del_panel()
    {
        var pendiente = new TaskCompletionSource<Result<IReadOnlyList<ResumenTareaAsistenteDto>>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mediador = new MediadorPorFuncion(p => p is ListarTareasAsistenteQuery ? pendiente.Task : Responder(p));
        Services.AddSingleton<IMediator>(mediador);
        var panel = Render<AsistenteIa>();
        await panel.InvokeAsync(_servicio.Abrir);
        var carga = panel.Find("button.vega-icono-boton[aria-pressed]").ClickAsync(new MouseEventArgs());
        panel.WaitForAssertion(() => panel.FindAll(".asistente-mensaje-vacio").Should().ContainSingle());

        var navegacion = Services.GetRequiredService<NavigationManager>();
        navegacion.NavigateTo(Vega.RutaPantallaCompleta);
        var pantalla = Abrir();
        pantalla.Find(".vega-nueva").Click();
        pendiente.SetResult(Result.Exito<IReadOnlyList<ResumenTareaAsistenteDto>>([_borrador]));
        await carga;
        navegacion.NavigateTo("/");

        panel.WaitForAssertion(() => panel.FindAll(".vega-bienvenida").Should().ContainSingle());
        panel.Find("button.vega-icono-boton[aria-pressed]").GetAttribute("aria-pressed").Should().Be("false");
    }

    [Fact]
    public async Task Nueva_conversacion_ignora_el_error_de_un_descarte_pendiente()
    {
        var pendiente = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        _descarte = pendiente.Task;
        var panel = Abrir();
        panel.Find("button.vega-icono-boton[aria-pressed]").Click();
        var descarte = panel.Find(".asistente-borrador-descartar").ClickAsync(new MouseEventArgs());
        panel.WaitForAssertion(() => _mediador.Enviadas.OfType<DescartarTareaAsistenteCommand>().Should().ContainSingle());

        panel.Find(".vega-nueva").Click();
        pendiente.SetResult(Result.Fallo(Error.Crear("Prueba.Descarte", "Error anterior")));
        await descarte;

        panel.FindAll(".vega-bienvenida").Should().ContainSingle();
        panel.FindAll("[role=alert]").Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_Visita_conserva_al_Trabajador_propuesto_al_anadir_otro(bool cambiarFechaAntes)
    {
        const string campo = ObtenerCandidatosAsistenteQueryHandler.CampoTrabajadores;
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var opciones = new OpcionesPlanAsistenteDto(Destino, new Dictionary<string, IReadOnlyList<OpcionDatoPlanDto>>
        {
            [campo] = [new(a, "Persona A"), new(b, "Persona B")],
        });
        var plan = new PlanPropuestoDto(SituacionPlan.Propuesto, CatalogoOrdenesAsistente.VisitaPuntualACentro, 90,
            [new(campo, "Trabajadores", true, a, "Persona A", _tenant, 90, null),
             new(TiposDatoPlan.CampoFechaInicio, "Inicio", true, null, null, null, 0, "Pendiente")],
            new TenantDestinoDto(SituacionTenantDestino.Unico, Destino, [], "Destino de prueba"), true, null);
        _propuesta.SetResult(Result.Exito(plan));
        var mediador = new MediadorPorFuncion(p => p switch
        {
            ObtenerOpcionesPlanAsistenteQuery => opciones,
            CompletarPlanTareaAsistenteCommand cambio => Result.Exito(new PlanCompletadoDto(plan with
            {
                Datos = plan.Datos.Select(d => d with { Valor = cambio.Valores.SingleOrDefault(v => v.Campo == d.Campo) }).ToList(),
            }, Guid.NewGuid())),
            _ => Responder(p),
        });
        Services.AddSingleton<IMediator>(mediador);
        var panel = Abrir();
        await Enviar(panel, operativo: true);

        const string casillas = ".plan-multiple input";
        panel.FindAll(casillas).Select(c => c.HasAttribute("checked")).Should().Equal(true, false);
        if (cambiarFechaAntes)
        {
            panel.Find("input[type=date]").Change("2027-01-15");
            var cambioFecha = mediador.Enviadas.OfType<CompletarPlanTareaAsistenteCommand>().Should().ContainSingle().Which;
            cambioFecha.Valores.Single(v => v.Campo == TiposDatoPlan.CampoFechaInicio).Fecha.Should().Be(new DateOnly(2027, 1, 15));
            panel.FindAll(casillas)[0].HasAttribute("checked").Should().BeTrue();
        }
        panel.FindAll(casillas)[1].Change(true);

        var valores = mediador.Enviadas.OfType<CompletarPlanTareaAsistenteCommand>().Last().Valores;
        valores.Single(v => v.Campo == campo).Ids.Should().Equal(a, b);
        panel.FindAll(casillas).Select(c => c.HasAttribute("checked")).Should().Equal(true, true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Nueva_conversacion_ignora_la_respuesta_pendiente_del_mismo_Tenant_propietario(bool operativo)
    {
        var panel = Abrir();
        var envio = Enviar(panel, operativo);
        panel.WaitForAssertion(() => _mediador.Enviadas.Should().Contain(
            p => operativo ? p is ProponerPlanDeTareaAsistenteCommand : p is PreguntarAlAsistenteQuery));
        _servicio.Hilo.Should().ContainSingle();

        panel.Find(".vega-nueva").Click();
        LiberarRespuestas();
        await envio;

        _servicio.Hilo.Should().BeEmpty();
        _servicio.Historial.Should().BeEmpty();
        panel.FindAll(".vega-bienvenida").Should().ContainSingle();
        panel.FindAll(".vega-a").Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Nueva_conversacion_durante_el_reajuste_impide_enviar_el_texto_anterior(bool operativo)
    {
        var reajuste = _modulo.SetupVoid("reajustarCampo", _ => true);
        LiberarRespuestas();
        var panel = Abrir();
        var envio = Enviar(panel, operativo);
        panel.WaitForAssertion(() => _modulo.VerifyInvoke("reajustarCampo"));

        panel.Find(".vega-nueva").Click();
        reajuste.SetVoidResult();
        await envio;

        _mediador.Enviadas.OfType<CrearTareaAsistenteCommand>().Should().BeEmpty();
        _mediador.Enviadas.OfType<PreguntarAlAsistenteQuery>().Should().BeEmpty();
        _servicio.Historial.Should().BeEmpty();
        _servicio.Hilo.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_modo_del_envio_se_fija_antes_de_reajustar_el_campo(bool operativo)
    {
        var reajuste = _modulo.SetupVoid("reajustarCampo", _ => true);
        LiberarRespuestas();
        var panel = Abrir();
        var envio = Enviar(panel, operativo);
        panel.WaitForAssertion(() => _modulo.VerifyInvoke("reajustarCampo"));
        _mediador.Enviadas.OfType<CrearTareaAsistenteCommand>().Should().BeEmpty();
        _mediador.Enviadas.OfType<PreguntarAlAsistenteQuery>().Should().BeEmpty();

        panel.FindAll(".asistente-modo")[operativo ? 1 : 0].Click();
        panel.FindAll(".asistente-modo")[operativo ? 1 : 0].GetAttribute("aria-pressed").Should().Be("true");
        reajuste.SetVoidResult();
        await envio;

        var ordenes = _mediador.Enviadas.OfType<CrearTareaAsistenteCommand>();
        var consultas = _mediador.Enviadas.OfType<PreguntarAlAsistenteQuery>();
        if (operativo)
        {
            ordenes.Should().ContainSingle().Which.TextoOriginal.Should().Be(Texto);
            consultas.Should().BeEmpty();
        }
        else
        {
            consultas.Should().ContainSingle().Which.Historial.Single().Texto.Should().Be(Texto);
            ordenes.Should().BeEmpty();
        }
    }
}
