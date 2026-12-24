using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace CaeManager.Web.Tests;

public partial class InicioGen2Tests
{
    [Theory]
    [InlineData("es-ES", PapelActivo.Inbound, "Tu trabajo de hoy", "Dar de alta contrato", "6 documentos por validar.")]
    [InlineData("ca-ES", PapelActivo.TenantDeOrigen, "La teva feina d’avui", "Donar d’alta el contracte", "6 documents per validar.")]
    public void El_Gestor_CAE_ve_las_cuatro_tareas_con_la_primera_en_curso(
        string cultura, PapelActivo papel, string titulo, string alta, string cifra)
    {
        var mediador = PrepararInicioInbound(papel: papel);
        mediador.InicioInbound = CifrasInbound(documentos: 6, empresas: 1);

        var bloque = Renderizar(mediador, cultura: cultura).FindComponent<TrabajoDeHoy>();

        bloque.Find("h2").TextContent.Should().Be(titulo);
        var pasos = bloque.FindAll("ol > li");
        pasos.Should().HaveCount(4);
        pasos[0].GetAttribute("aria-current").Should().Be("step");
        pasos[0].QuerySelector("a.boton-primario")!.TextContent.Trim().Should().Be(alta);
        pasos[0].QuerySelector("a.boton-primario")!.GetAttribute("href").Should().Be("/inbound/contratos");
        bloque.FindAll("a.boton-primario").Should().ContainSingle();
        pasos[1].QuerySelector("a")!.GetAttribute("href").Should().Be("/inbound/validacion");
        pasos[1].QuerySelector("[data-cifra]")!.TextContent.Should().Be(cifra);
        pasos[2].QuerySelectorAll("a, button, [data-cifra]").Should().BeEmpty("no hay consulta ni pantalla de correo");
        pasos[3].QuerySelector("a")!.GetAttribute("href").Should().Be("/inbound/documentacion-pendiente");
        pasos[3].QuerySelector("[data-cifra]")!.TextContent.Should().StartWith("1 ");
        mediador.ConsultasInicioInbound.Should().Be(1);
    }

    [Theory]
    [InlineData(null, null, 0, null, null)]
    [InlineData(0, 0, 0, null, null)]
    [InlineData(1, 0, 2, "1 documento por validar.", null)]
    [InlineData(2, 3, 2, "2 documentos por validar.", "3 Empresas contratistas con documentación pendiente.")]
    public void Una_cifra_que_no_se_puede_afirmar_no_se_pinta(
        int? documentos, int? empresas, int sinValorar, string? validar, string? reclamar)
    {
        var mediador = PrepararInicioInbound();
        mediador.InicioInbound = CifrasInbound(documentos, empresas, sinValorar);

        var pasos = Renderizar(mediador).FindComponent<TrabajoDeHoy>().FindAll("ol > li");

        pasos[1].QuerySelector("[data-cifra]")?.TextContent.Should().Be(validar);
        (pasos[1].QuerySelector("[data-cifra]") is null).Should().Be(validar is null);
        pasos[3].QuerySelector("[data-cifra]")?.TextContent.Should().Be(reclamar);
        (pasos[3].QuerySelector("[data-cifra]") is null).Should().Be(reclamar is null);
    }

    [Theory]
    [InlineData(false, true, Roles.GestorCae, PapelActivo.Inbound)]
    [InlineData(true, false, Roles.GestorCae, PapelActivo.Inbound)]
    [InlineData(true, true, Roles.Consulta, PapelActivo.Inbound)]
    [InlineData(true, true, Roles.GestorCae, PapelActivo.Outbound)]
    [InlineData(true, true, Roles.GestorCae, PapelActivo.OperacionQueYaNoAutoriza)]
    public void Sin_linea_validacion_habilitada_o_capacidad_no_hay_bloque_ni_lecturas(
        bool vigente, bool habilitada, string rol, PapelActivo papel)
    {
        var mediador = PrepararInicioInbound(rol, papel, new LineaDePrueba { Vigente = vigente }, habilitada);

        var cut = Renderizar(mediador, rol: rol);

        cut.FindComponent<TrabajoDeHoy>().Markup.Trim().Should().BeEmpty();
        mediador.ConsultasInicioInbound.Should().Be(0);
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
        cut.FindComponent<TrabajoDeHoy>().FindAll("ol > li").Should().HaveCount(vigente ? 4 : 0);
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
        mediador.ConsultasInicioInbound.Should().Be(0);
    }

    [Fact]
    public void Si_fallan_las_cifras_quedan_las_tareas_sin_cifra_y_el_fallo_se_registra_sin_datos_personales()
    {
        var mediador = PrepararInicioInbound();
        var registro = new RegistroQueCapturaTodo<TrabajoDeHoy>();
        Services.AddSingleton<ILogger<TrabajoDeHoy>>(registro);
        var causa = new PostgresException("persona@ejemplo.test", "ERROR", "ERROR", "57014");
        var error = new InvalidOperationException("otra@ejemplo.test", causa);
        mediador.FalloInicioInbound = error;

        var cut = Renderizar(mediador);
        var bloque = cut.FindComponent<TrabajoDeHoy>();

        bloque.FindAll("ol > li").Should().HaveCount(4);
        bloque.FindAll("[data-cifra]").Should().BeEmpty();
        cut.FindAll("[data-limite-errores]").Should().BeEmpty();
        registro.DebeEstarLimpioDeDatosPersonales(error.Message, causa.MessageText);
        var entrada = registro.Entradas.Should().ContainSingle().Which;
        entrada.Nivel.Should().Be(LogLevel.Error);
        entrada.Contenido.Should().Contain(DiagnosticoExcepcion.Describir(error));
        var alerta = Services.GetRequiredService<IAlertaOperativa>().Should().BeOfType<AlertaMudaDeInicio>().Which;
        var captura = alerta.CapturadasSinMensaje.Should().ContainSingle().Which;
        captura.Codigo.Should().Be("Inbound.Inicio.CifrasNoCalculadas");
        captura.Excepcion.Should().BeSameAs(error);
    }

    [Fact]
    public void Una_cancelacion_ajena_a_salir_de_la_pantalla_se_registra_como_aviso_y_no_como_fallo()
    {
        var mediador = PrepararInicioInbound();
        var registro = new RegistroQueCapturaTodo<TrabajoDeHoy>();
        Services.AddSingleton<ILogger<TrabajoDeHoy>>(registro);
        mediador.FalloInicioInbound = new OperationCanceledException();

        var bloque = Renderizar(mediador).FindComponent<TrabajoDeHoy>();

        bloque.FindAll("ol > li").Should().HaveCount(4);
        bloque.FindAll("[data-cifra]").Should().BeEmpty();
        mediador.ConsultasInicioInbound.Should().Be(1);
        registro.Entradas.Should().ContainSingle("las cifras faltan en una pantalla que se sigue viendo").Which.Nivel.Should().Be(LogLevel.Warning);
        Services.GetRequiredService<IAlertaOperativa>().Should().BeOfType<AlertaMudaDeInicio>()
            .Which.CapturadasSinMensaje.Should().BeEmpty();
    }

    [Fact]
    public async Task Las_tareas_salen_sin_esperar_a_las_cifras_y_salir_cancela_la_consulta()
    {
        var mediador = PrepararInicioInbound();
        var registro = new RegistroQueCapturaTodo<TrabajoDeHoy>();
        Services.AddSingleton<ILogger<TrabajoDeHoy>>(registro);
        var pendiente = new TaskCompletionSource<InicioInboundDto?>();
        mediador.InicioInboundPendiente = pendiente.Task;

        // En el sitio del bloque del Inicio, no además: la consulta pendiente retiene la puerta que otro bloque pediría.
        ComponentFactories.Add<TrabajoDeHoy>(() => new TrabajoDeHoyObservado());

        var bloque = Renderizar(mediador).FindComponent<TrabajoDeHoy>();

        bloque.FindAll("ol > li").Should().HaveCount(4);
        bloque.FindAll("[data-cifra]").Should().BeEmpty();
        var inicio = bloque.Instance.Should().BeOfType<TrabajoDeHoyObservado>().Which.Inicio;
        var token = mediador.TokenInicioInbound;
        token.IsCancellationRequested.Should().BeFalse();
        await DisposeComponentsAsync();
        token.IsCancellationRequested.Should().BeTrue("salir del Inicio corta la lectura entre Tenants");
        pendiente.SetCanceled(token);
        await inicio.WaitAsync(TimeSpan.FromSeconds(5));
        registro.Entradas.Should().BeEmpty("salir de la pantalla no es un fallo");
    }

    /// <summary>Deja esperar a que el bloque termine de cargar, también después de salir de la pantalla.</summary>
    private sealed class TrabajoDeHoyObservado : TrabajoDeHoy
    {
        public Task Inicio { get; private set; } = Task.CompletedTask;

        protected override Task OnInitializedAsync() => Inicio = base.OnInitializedAsync();
    }

    private static InicioInboundDto CifrasInbound(int? documentos, int? empresas, int sinValorar = 0) =>
        new(new DateOnly(2026, 3, 2), documentos,
            empresas is { } total ? new ReclamacionesInicioInboundDto(total, 0, total, sinValorar) : null);

    private MediadorDeInicio PrepararInicioInbound(string rol = Roles.GestorCae, PapelActivo papel = PapelActivo.Inbound,
        LineaDePrueba? linea = null, bool habilitada = true, bool aviso = false)
    {
        var mediador = new MediadorDeInicio { Kpis = KpisACero() with { TrabajadoresActivos = 1 } };
        InboundServicios.Registrar(Services);
        Services.AddLogging();
        Services.AddSingleton<IAlertaOperativa>(new AlertaMudaDeInicio());
        Services.AddSingleton<IAvisoContratoTenantTec>(aviso ? new AvisosDePrueba(AvisoPendiente()) : new AvisosDePrueba());
        Services.AddSingleton<ILineaInboundVigente>(linea ?? new LineaDePrueba());
        Services.AddSingleton<IAutorizacionInbound>(new AutorizacionInbound(new UsuarioInbound(rol, papel)));
        Services.AddSingleton(Options.Create(new OpcionesValidacionInbound { Habilitado = habilitada }));
        Services.AddSingleton<ISender>(mediador);
        Services.AddSingleton<ICurrentUserService>(new UsuarioInbound(rol, papel));
        return mediador;
    }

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
