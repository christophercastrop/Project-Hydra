using System.Globalization;
using Bunit;
using CaeManager.Application.Plataforma.Queries.ObtenerConcesionesAprovisionamiento;
using CaeManager.Domain.Plataforma;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Plataforma.Pages;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

public class AbrirAprovisionamientoTests : BunitContext
{
    private sealed class Antifalsificacion : AntiforgeryStateProvider
    {
        public AntiforgeryRequestToken? Token { get; set; } = new("prueba", "__RequestVerificationToken");
        public override AntiforgeryRequestToken? GetAntiforgeryToken() => Token;
    }

    private readonly Antifalsificacion _antifalsificacion = new();
    private Func<object?> _responder = () => null;

    public AbrirAprovisionamientoTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddScoped<ToastService>();
        Services.AddSingleton<AntiforgeryStateProvider>(_antifalsificacion);
        Services.AddSingleton<IMediator>(new MediadorPorFuncion(p => p is ObtenerConcesionesAprovisionamientoQuery
            ? _responder() : throw new InvalidOperationException()));
    }

    private static ConcesionAprovisionamientoDto Vigente(string nombre) =>
        new(Guid.NewGuid(), Guid.NewGuid(), nombre, DateTime.UtcNow.AddDays(1));

    [Fact]
    public void Un_acto_desconocido_no_consulta_concesiones_para_abrir_una_sesion()
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo("/plataforma/abrir-aprovisionamiento?acto=desconocido");
        var pagina = Mostrar(Vigente("Delta"));

        ((MediadorPorFuncion)Services.GetRequiredService<IMediator>()).Enviadas.Should().BeEmpty();
        pagina.FindAll("select").Should().BeEmpty();
    }

    [Theory]
    [InlineData("administrador", CapacidadPrivilegio.ConcesionAdministrador)]
    [InlineData("revocacion", CapacidadPrivilegio.RevocacionOperadorCaeExterno)]
    public async Task La_apertura_conserva_el_acto_en_la_consulta_y_el_retorno(string acto, CapacidadPrivilegio capacidad)
    {
        var ruta = $"/plataforma/abrir-aprovisionamiento?acto={acto}";
        Services.GetRequiredService<NavigationManager>().NavigateTo(ruta);
        var opcion = Vigente("Delta");
        var pagina = Mostrar(opcion);
        var mediador = (MediadorPorFuncion)Services.GetRequiredService<IMediator>();
        mediador.Enviadas.OfType<ObtenerConcesionesAprovisionamientoQuery>()
            .Should().ContainSingle().Which.Capacidad.Should().Be(capacidad);
        pagina.Find("select").TextContent.Should().Contain(opcion.TenantObjetivoId.ToString());
        await pagina.Find("select").ChangeAsync(new ChangeEventArgs { Value = $"{opcion.ConcesionId:N}/{opcion.TenantObjetivoId:N}" });
        pagina.Find("input[name=returnUrl]").GetAttribute("value").Should().Be(ruta);
    }

    private IRenderedComponent<AbrirAprovisionamiento> Mostrar(params ConcesionAprovisionamientoDto[] opciones) =>
        MostrarConRespuesta(() => opciones);

    private IRenderedComponent<AbrirAprovisionamiento> MostrarConRespuesta(Func<object?> responder)
    {
        _responder = responder;
        return Render<AbrirAprovisionamiento>();
    }

    [Fact]
    public async Task Mientras_carga_no_acepta_identificadores_de_la_url_y_tras_el_error_permite_reintentar()
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo(
            $"/plataforma/abrir-aprovisionamiento?tenantObjetivoId={Guid.NewGuid()}&concesionPrivilegioId={Guid.NewGuid()}");
        var pendiente = new TaskCompletionSource<IReadOnlyList<ConcesionAprovisionamientoDto>?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var intentos = 0;
        var cut = MostrarConRespuesta(() => ++intentos == 1 ? pendiente.Task : new[] { Vigente("Delta") });

        cut.Find("[aria-busy=true]");
        cut.FindAll("select, form").Should().BeEmpty();
        pendiente.SetException(new InvalidOperationException("detalle interno"));
        cut.WaitForAssertion(() => cut.Find("[role=alert]").TextContent.Should().Contain("No se pudo preparar"));
        cut.Markup.Should().NotContain("detalle interno");
        cut.FindAll("select, form").Should().BeEmpty();

        await cut.Find("button").ClickAsync(new MouseEventArgs());

        intentos.Should().Be(2);
        cut.Find("select").TextContent.Should().Contain("Delta");
        cut.FindAll("form, [role=alert]").Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Sin_concesiones_o_con_la_unica_caducada_no_hay_formulario(bool caducada)
    {
        var cut = caducada ? Mostrar(Vigente("Delta") with { HastaUtc = DateTime.UtcNow.AddMinutes(-1) }) : Mostrar();

        cut.Find("[role=status]").TextContent.Should().Contain("No tienes concesiones vigentes");
        cut.FindAll("a[href='/plataforma/conceder-aprovisionamiento']").Should().ContainSingle();
        cut.Markup.Should().NotContain("Delta");
        cut.FindAll("select, form").Should().BeEmpty();
    }

    [Theory]
    [InlineData("es-ES", "Hasta el")]
    [InlineData("ca-ES", "Fins al dia")]
    public void El_fin_de_la_concesion_se_muestra_en_hora_peninsular_del_dia_siguiente(string idioma, string hasta)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            var finUtc = new DateTime(DateTime.UtcNow.Year + 1, 12, 10, 23, 30, 0, DateTimeKind.Utc);
            var finPeninsular = new DateTime(finUtc.Year, 12, 11, 0, 30, 0);

            var cut = Mostrar(Vigente("Delta") with { HastaUtc = finUtc });

            cut.Find("option:last-child").TextContent.Should().Be($"Delta · {hasta} {finPeninsular:g}");
        }
        finally { CultureInfo.CurrentUICulture = anterior; }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Al_cambiar_de_pareja_se_recrea_el_formulario_con_el_token_actual_y_el_envio_bloqueado(bool mismaConcesion)
    {
        var una = Vigente("Delta");
        var otra = mismaConcesion
            ? Vigente("Norte") with { ConcesionId = una.ConcesionId }
            : Vigente("Delta") with { TenantObjetivoId = una.TenantObjetivoId };
        var cut = Mostrar(una, otra, Vigente("Sur") with { HastaUtc = DateTime.UtcNow.AddDays(-1) });

        cut.FindAll("option").Should().HaveCount(3);
        cut.Find("select").TextContent.Should().Contain("Delta").And.Contain(otra.Organizacion).And.NotContain("Sur");
        cut.FindAll("form").Should().BeEmpty();
        await cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = $"{una.ConcesionId:N}/{una.TenantObjetivoId:N}" });
        await EscribirAsync(cut, "motivo", "Verificar la organización");
        await EscribirAsync(cut, "horasDeVentana", "3");
        cut.Find("button[type=submit]").HasAttribute("disabled").Should().BeFalse();
        var campoAnterior = cut.FindComponent<CampoTexto>().Instance;
        _antifalsificacion.Token = new("actual", "__RequestVerificationToken");

        await cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = $"{otra.ConcesionId:N}/{otra.TenantObjetivoId:N}" });

        cut.FindComponent<CampoTexto>().Instance.Should().NotBeSameAs(campoAnterior);
        var form = cut.Find("form[method=post][action='/cuenta/soporte/abrir']");
        string? Valor(string nombre) => form.QuerySelector($"input[name='{nombre}']")!.GetAttribute("value");
        Valor("__RequestVerificationToken").Should().Be("actual");
        Valor("returnUrl").Should().Be("/plataforma/abrir-aprovisionamiento");
        Valor("concesionPrivilegioId").Should().Be(otra.ConcesionId.ToString());
        Valor("tenantObjetivoId").Should().Be(otra.TenantObjetivoId.ToString());
        Valor("motivo").Should().BeNullOrEmpty();
        Valor("horasDeVentana").Should().Be("1");
        cut.Find("button[type=submit]").HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public async Task El_motivo_es_obligatorio_y_la_duracion_solo_admite_de_una_a_cuatro_horas_enteras()
    {
        var opcion = Vigente("Delta");
        var cut = Mostrar(opcion);
        await cut.Find("select").ChangeAsync(new ChangeEventArgs { Value = $"{opcion.ConcesionId:N}/{opcion.TenantObjetivoId:N}" });
        bool Bloqueado() => cut.Find("button[type=submit]").HasAttribute("disabled");

        var motivo = cut.Find("input[name=motivo]");
        motivo.HasAttribute("required").Should().BeTrue();
        motivo.GetAttribute("maxlength").Should().Be("500");
        Bloqueado().Should().BeTrue();
        await EscribirAsync(cut, "motivo", "   ");
        Bloqueado().Should().BeTrue();
        await EscribirAsync(cut, "motivo", "\t\u00A0");
        Bloqueado().Should().BeTrue();
        await EscribirAsync(cut, "motivo", "Activar Valida");
        Bloqueado().Should().BeFalse();
        foreach (var horas in new[] { "0", "1.5", "5", "" })
        {
            await EscribirAsync(cut, "horasDeVentana", horas);
            Bloqueado().Should().BeTrue();
        }
        await EscribirAsync(cut, "horasDeVentana", "4");
        Bloqueado().Should().BeFalse();
    }

    [Theory]
    [InlineData("es-ES", "Tu rol no permite abrir", "vigencia")]
    [InlineData("ca-ES", "El teu rol no permet obrir", "vigència")]
    public void El_rechazo_por_rol_no_se_atribuye_a_la_vigencia(string idioma, string mensaje, string vigencia)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            Services.GetRequiredService<NavigationManager>().NavigateTo(
                "/plataforma/abrir-aprovisionamiento?errorSoporte=Autorizacion.SoloLectura");

            var cut = Mostrar(Vigente("Delta"));

            cut.Find("[role=alert]").TextContent.Should().Contain(mensaje).And.NotContain(vigencia)
                .And.NotContain("vigent").And.NotContain("Autorizacion.SoloLectura");
        }
        finally { CultureInfo.CurrentUICulture = anterior; }
    }

    [Theory]
    [InlineData("SesionPrivilegiada.TotpNoVerificado", "código")]
    [InlineData("SesionPrivilegiada.SinDobleFactor", "dos pasos")]
    [InlineData("detalle-interno", "No se pudo abrir")]
    public void Traduce_el_fallo_del_post_sin_reflejar_el_codigo(string codigo, string texto)
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo($"/plataforma/abrir-aprovisionamiento?errorSoporte={codigo}");

        var cut = Mostrar(Vigente("Delta"));

        cut.Find("[role=alert]").TextContent.Should().Contain(texto).And.NotContain(codigo);
    }

    [Fact]
    public void Sin_token_no_ofrece_el_post()
    {
        _antifalsificacion.Token = null;
        var cut = Mostrar(Vigente("Delta"));

        cut.Find("[role=alert]");
        cut.FindAll("select, form").Should().BeEmpty();
    }

    [Fact]
    public void Si_la_consulta_deniega_el_contexto_no_expone_las_opciones()
    {
        var cut = MostrarConRespuesta(() => null);

        cut.Find("[role=status]").TextContent.Should().Contain("vuelve primero");
        cut.FindAll("select, form").Should().BeEmpty();
    }

    private static async Task EscribirAsync(IRenderedComponent<AbrirAprovisionamiento> cut, string nombre, string valor)
    {
        var campo = cut.Find($"input[name={nombre}]");
        await campo.InputAsync(new ChangeEventArgs { Value = valor });
        await campo.BlurAsync(new FocusEventArgs());
    }
}
