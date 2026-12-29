using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.CatalogoBase.Queries;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.TieneContratoAccesoVinculado;
using CaeManager.Application.Inbound.PerfilesTrabajador.Commands.DeclararPerfilTrabajador;
using CaeManager.Application.Inbound.PerfilesTrabajador.Queries;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.PerfilesTrabajador;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound;
using CaeManager.Web.Features.Inbound.TenantTec.Components;
using CaeManager.Web.Features.Trabajadores.Components;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CaeManager.Web.Tests;

public partial class Trabajador360Gen2Tests
{
    private sealed partial class MediatorFalso
    {
        public bool PerfilHabilitado { get; set; }
        public PerfilTrabajadorDto? Perfil { get; set; }
        public Func<DeclararPerfilTrabajadorCommand, Result<Guid>>? Declarar { get; set; }

        private object? ResponderPerfil(object solicitud) => solicitud switch
        {
            TieneContratoAccesoVinculadoQuery => true,
            ObtenerPerfilTrabajadorQuery q when Detalles.ContainsKey(q.TrabajadorId) => Perfil,
            ObtenerCatalogoBaseQuery => new CatalogoBaseDto(
                [new(Guid.NewGuid(), "soldadura", "Soldadura", [])],
                [new(Guid.NewGuid(), "polvo", "Polvo", false, []), new(Guid.NewGuid(), "ruido", "Ruido", false, [])]),
            DeclararPerfilTrabajadorCommand c => Declarar!(c),
            _ => throw new NotSupportedException(solicitud.GetType().Name)
        };
    }

    private async Task<(MediatorFalso, IRenderedComponent<PanelPerfilTrabajador>)> AbrirPerfil(
        Guid id, PerfilTrabajadorDto? perfil)
    {
        InboundServicios.Registrar(Services);
        var mediador = ConTrabajador(id);
        mediador.PerfilHabilitado = true;
        mediador.Perfil = perfil;
        var ficha = Renderizar(id);
        await AbrirPestanaAsync(ficha, "Ficha");
        return (mediador, ficha.FindComponent<PanelPerfilTrabajador>());
    }

    private static Task PulsarPerfil(IRenderedComponent<PanelPerfilTrabajador> panel, string texto) =>
        panel.FindAll("button").Single(b => b.TextContent.Trim() == texto).ClickAsync(new MouseEventArgs());

    private static string ValorCampoPerfil(IRenderedComponent<PanelPerfilTrabajador> panel, string etiqueta) =>
        panel.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == etiqueta).Instance.Valor;

    [Fact]
    public async Task Declarar_desde_la_ficha_envia_los_codigos_y_recarga_la_declaracion_vigente()
    {
        var id = Guid.NewGuid();
        var (mediador, panel) = await AbrirPerfil(id, new(null, null, true));
        mediador.Declarar = _ =>
        {
            mediador.Perfil = new(new(new(2026, 12, 8), "montador", ["soldadura"], ["polvo"], Guid.NewGuid()), null, true);
            return Result.Exito(Guid.NewGuid());
        };
        await PulsarPerfil(panel, "Declarar el perfil del trabajador");
        await panel.Find("[data-campo=puesto]").InputAsync(new ChangeEventArgs { Value = "montador" });
        await panel.Find("[value=soldadura]").ChangeAsync(new ChangeEventArgs { Value = true });
        await panel.Find("[value=polvo]").ChangeAsync(new ChangeEventArgs { Value = true });
        await PulsarPerfil(panel, "Guardar el perfil del trabajador");
        mediador.Enviadas.OfType<DeclararPerfilTrabajadorCommand>().Should().BeEmpty();
        await panel.Find("[data-campo=convenio]").InputAsync(new ChangeEventArgs { Value = "01234567890123" });
        await PulsarPerfil(panel, "Guardar el perfil del trabajador");

        var alta = mediador.Enviadas.OfType<DeclararPerfilTrabajadorCommand>().Should().ContainSingle().Which;
        alta.Should().BeEquivalentTo(new DeclararPerfilTrabajadorCommand(id, "montador", ["soldadura"], ["polvo"], "01234567890123",
            ExigirSinPerfil: true));
        panel.Markup.Should().Contain("Vigente desde el 08/12/2026").And.Contain("Soldadura").And.Contain("Polvo")
            .And.NotContain("01234567890123");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_alta_en_conflicto_solo_pasa_a_edicion_si_se_vuelve_a_confirmar(bool respuestaPerdida)
    {
        var (mediador, panel) = await AbrirPerfil(Guid.NewGuid(), new(null, null, true));
        var guardada = new DeclaracionPerfilTrabajador(new(2026, 12, 8), "soldador", ["soldadura"], [], Guid.NewGuid());
        await PulsarPerfil(panel, "Declarar el perfil del trabajador");
        await panel.Find("[data-campo=puesto]").InputAsync(new ChangeEventArgs { Value = "montador" });
        await panel.Find("[data-campo=convenio]").InputAsync(new ChangeEventArgs { Value = "01234567890123" });
        mediador.Perfil = new(guardada, null, true);
        if (respuestaPerdida)
        {
            mediador.Declarar = _ => throw new TimeoutException();
            await PulsarPerfil(panel, "Guardar el perfil del trabajador");
            panel.Find("[role=alert]").TextContent.Should().Be("Es posible que el perfil del trabajador se haya guardado. " +
                "Recarga la página para comprobarlo antes de volver a intentarlo.");
        }
        mediador.Declarar = _ => Result.Fallo<Guid>(DeclararPerfilTrabajadorErrores.Conflicto);
        await PulsarPerfil(panel, "Guardar el perfil del trabajador");

        mediador.Enviadas.OfType<DeclararPerfilTrabajadorCommand>().Should().HaveCount(respuestaPerdida ? 2 : 1)
            .And.OnlyContain(c => c.ExigirSinPerfil && c.Version == Guid.Empty);
        panel.Markup.Should().Contain("soldador").And.Contain("El convenio también puede haber cambiado");
        ValorCampoPerfil(panel, "Código del puesto").Should().Be("montador");

        mediador.Declarar = _ => Result.Exito(Guid.NewGuid());
        await PulsarPerfil(panel, "Guardar el perfil del trabajador");
        var edicion = mediador.Enviadas.OfType<DeclararPerfilTrabajadorCommand>().Last();
        edicion.ExigirSinPerfil.Should().BeFalse();
        edicion.Version.Should().Be(guardada.Version);
        edicion.CodigoPuesto.Should().Be("montador");
        edicion.CodigosActividades.Should().Equal("soldadura");
    }

    [Fact]
    public async Task Al_cambiar_de_dia_se_actualiza_la_vigencia_sin_atribuir_el_conflicto_a_otra_persona()
    {
        var hoy = new DeclaracionPerfilTrabajador(new(2026, 12, 8), "montador", [], [], Guid.NewGuid());
        var siguiente = new DeclaracionPerfilTrabajador(new(2026, 12, 9), "soldador", [], [], Guid.NewGuid());
        var (mediador, panel) = await AbrirPerfil(Guid.NewGuid(), new(hoy, siguiente, true));
        mediador.Declarar = _ =>
        {
            mediador.Perfil = new(siguiente, null, true);
            return Result.Fallo<Guid>(DeclararPerfilTrabajadorErrores.Conflicto);
        };
        await PulsarPerfil(panel, "Editar el perfil del trabajador");
        await panel.Find("[data-campo=puesto]").InputAsync(new ChangeEventArgs { Value = "gruista" });
        await PulsarPerfil(panel, "Guardar el perfil del trabajador");

        panel.Markup.Should().Contain("Vigente desde el 09/12/2026").And.Contain("o su vigencia")
            .And.NotContain("Otra persona").And.NotContain("Con efecto desde el 09/12/2026");
        ValorCampoPerfil(panel, "Código del convenio colectivo (14 dígitos)").Should().BeNullOrEmpty();
        ValorCampoPerfil(panel, "Código del puesto").Should().Be("gruista");
    }

    [Fact]
    public async Task Editar_manana_recarga_tras_conflicto_y_reenvia_el_borrador_solo_al_confirmar()
    {
        var hoy = new DeclaracionPerfilTrabajador(new(2026, 12, 8), "montador", [], [], Guid.NewGuid());
        var manana = new DeclaracionPerfilTrabajador(new(2026, 12, 9), "soldador", ["soldadura"], ["polvo"], Guid.NewGuid());
        var nueva = manana with { Version = Guid.NewGuid(), CodigoPuesto = "gruista", CodigosRiesgos = ["polvo", "ruido"] };
        var (mediador, panel) = await AbrirPerfil(Guid.NewGuid(), new(hoy, manana, true));
        mediador.Declarar = _ =>
        {
            mediador.Perfil = new(hoy, nueva, true);
            return Result.Fallo<Guid>(DeclararPerfilTrabajadorErrores.Conflicto);
        };
        panel.Markup.Should().Contain("montador").And.Contain("Con efecto desde el 09/12/2026").And.Contain("soldador");
        await PulsarPerfil(panel, "Editar el perfil del trabajador");
        ValorCampoPerfil(panel, "Código del puesto").Should().Be("soldador");
        await panel.Find("[data-campo=puesto]").InputAsync(new ChangeEventArgs { Value = "electricista" });
        await panel.Find("[value=polvo]").ChangeAsync(new ChangeEventArgs { Value = false });
        await panel.Find("[data-campo=convenio]").InputAsync(new ChangeEventArgs { Value = "98765432101234" });
        await PulsarPerfil(panel, "Guardar el perfil del trabajador");
        var primero = mediador.Enviadas.OfType<DeclararPerfilTrabajadorCommand>().Should().ContainSingle().Which;
        primero.Version.Should().Be(manana.Version);
        panel.Markup.Should().Contain("gruista").And.Contain("El convenio también puede haber cambiado");
        mediador.Declarar = _ => Result.Exito(Guid.NewGuid());
        await PulsarPerfil(panel, "Guardar el perfil del trabajador");
        var segundo = mediador.Enviadas.OfType<DeclararPerfilTrabajadorCommand>().Last();
        segundo.Version.Should().Be(nueva.Version);
        segundo.CodigoPuesto.Should().Be("electricista");
        segundo.CodigosActividades.Should().Equal("soldadura");
        segundo.CodigosRiesgos.Should().Equal(["ruido"], "se conserva el riesgo añadido por otra persona y se quita el desmarcado");
        segundo.CodigoConvenio.Should().Be("98765432101234");
    }

    [Fact]
    public async Task Los_fallos_de_guardado_y_recarga_se_registran_sin_datos_del_trabajador_ni_convenio()
    {
        var registro = new RegistroDelPanel();
        Services.AddSingleton<ILogger<PanelPerfilTrabajador>>(registro);
        var id = Guid.NewGuid();
        var (mediador, panel) = await AbrirPerfil(id, new(null, null, true));
        await PulsarPerfil(panel, "Declarar el perfil del trabajador");
        await panel.Find("[data-campo=puesto]").InputAsync(new ChangeEventArgs { Value = "montador" });
        await panel.Find("[data-campo=convenio]").InputAsync(new ChangeEventArgs { Value = "01234567890123" });
        mediador.Declarar = c => throw new InvalidOperationException($"{c.TrabajadorId} {c.CodigoPuesto} {c.CodigoConvenio}");
        await PulsarPerfil(panel, "Guardar el perfil del trabajador");
        registro.Errores.Should().ContainSingle().Which.Should().Contain("guardar").And.Contain("InvalidOperationException");

        mediador.Declarar = _ => Result.Fallo<Guid>(DeclararPerfilTrabajadorErrores.Conflicto);
        mediador.Retener = p => p is ObtenerPerfilTrabajadorQuery ? Task.FromException(new TimeoutException($"{id} montador")) : null;
        await PulsarPerfil(panel, "Guardar el perfil del trabajador");
        registro.Errores.Should().HaveCount(2);
        registro.Errores.Last().Should().Contain("cargar").And.Contain("TimeoutException");
        string.Join(" ", registro.Errores).Should().NotContain(id.ToString()).And.NotContain("montador").And.NotContain("01234567890123");
    }

    [Fact]
    public async Task Reintentar_la_carga_dos_veces_hace_una_sola_consulta_y_no_tapa_el_editor()
    {
        var (mediador, panel) = await AbrirPerfil(Guid.NewGuid(), new(null, null, true));
        await PulsarPerfil(panel, "Declarar el perfil del trabajador");
        await panel.Find("[data-campo=puesto]").InputAsync(new ChangeEventArgs { Value = "montador" });
        await panel.Find("[data-campo=convenio]").InputAsync(new ChangeEventArgs { Value = "01234567890123" });
        mediador.Declarar = _ => Result.Fallo<Guid>(DeclararPerfilTrabajadorErrores.Conflicto);
        mediador.Retener = p => p is ObtenerPerfilTrabajadorQuery ? Task.FromException(new TimeoutException()) : null;
        await PulsarPerfil(panel, "Guardar el perfil del trabajador");
        var antes = mediador.Enviadas.OfType<ObtenerPerfilTrabajadorQuery>().Count();

        // La primera consulta acaba bien; la segunda, si llega a salir, falla después.
        var primera = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var segunda = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var esperas = new Queue<Task>([primera.Task, segunda.Task]);
        mediador.Retener = p => p is ObtenerPerfilTrabajadorQuery ? esperas.Dequeue() : null;
        var boton = panel.FindAll("button").Single(b => b.TextContent.Trim() == "Reintentar");
        var clics = new[] { boton.ClickAsync(new MouseEventArgs()), boton.ClickAsync(new MouseEventArgs()) };
        primera.SetResult();
        segunda.SetException(new TimeoutException());
        await Task.WhenAll(clics);

        ValorCampoPerfil(panel, "Código del puesto").Should().Be("montador", "el editor vuelve con lo escrito");
        mediador.Enviadas.OfType<ObtenerPerfilTrabajadorQuery>().Should().HaveCount(antes + 1);
    }

    private sealed class RegistroDelPanel : ILogger<PanelPerfilTrabajador>
    {
        public List<string> Errores { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error) Errores.Add(formatter(state, exception) + exception);
        }
    }

    [Fact]
    public async Task Un_panel_que_falla_no_oculta_los_paneles_hermanos_aunque_se_repita_su_tipo()
    {
        Services.AddSingleton<IAlertaOperativa, AlertaOperativaInerte>();
        Services.AddSingleton(new ComponenteFichaTrabajador(typeof(PanelQueFalla)));
        Services.AddSingleton(new ComponenteFichaTrabajador(typeof(PanelDePrueba)));
        Services.AddSingleton(new ComponenteFichaTrabajador(typeof(PanelDePrueba)));
        var id = Guid.NewGuid();
        ConTrabajador(id);
        var ficha = Renderizar(id);
        await AbrirPestanaAsync(ficha, "Ficha");
        ficha.Render();

        ficha.FindAll("[data-limite-errores]").Should().ContainSingle();
        ficha.FindComponents<PanelDePrueba>().Select(p => p.Instance.TrabajadorId).Should().Equal(id, id);
    }

    private sealed class PanelQueFalla : ComponentBase
    {
        [Parameter] public Guid TrabajadorId { get; set; }
        protected override void OnInitialized() => throw new InvalidOperationException();
    }

    private sealed class PanelDePrueba : ComponentBase
    {
        [Parameter] public Guid TrabajadorId { get; set; }
    }

    [Fact]
    public async Task Editar_exige_retirar_expresamente_un_codigo_inactivo_y_conserva_el_convenio_en_blanco()
    {
        var hoy = new DeclaracionPerfilTrabajador(new(2026, 12, 8), "montador", ["retirada"], [], Guid.NewGuid());
        var (mediador, panel) = await AbrirPerfil(Guid.NewGuid(), new(hoy, null, true));
        mediador.Declarar = _ => Result.Exito(Guid.NewGuid());
        await PulsarPerfil(panel, "Editar el perfil del trabajador");
        await PulsarPerfil(panel, "Guardar el perfil del trabajador");
        mediador.Enviadas.OfType<DeclararPerfilTrabajadorCommand>().Should().BeEmpty();
        await panel.Find("[value=retirada]").ChangeAsync(new ChangeEventArgs { Value = false });
        await PulsarPerfil(panel, "Guardar el perfil del trabajador");
        var cambio = mediador.Enviadas.OfType<DeclararPerfilTrabajadorCommand>().Should().ContainSingle().Which;
        cambio.Version.Should().Be(hoy.Version);
        cambio.CodigosActividades.Should().BeEmpty();
        cambio.CodigoConvenio.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Trabajador_ajeno_sin_datos_y_Trabajador_visible_sin_capacidad_solo_lectura(bool ajeno)
    {
        var vigente = new DeclaracionPerfilTrabajador(new(2026, 12, 8), "montador", [], [], Guid.NewGuid());
        var (mediador, panel) = await AbrirPerfil(Guid.NewGuid(), ajeno ? null : new(vigente, null, false));
        if (ajeno) panel.Markup.Trim().Should().BeEmpty();
        else panel.Markup.Should().Contain("montador");
        panel.FindAll("button, input").Should().BeEmpty();
        mediador.Enviadas.OfType<DeclararPerfilTrabajadorCommand>().Should().BeEmpty();
    }
}
