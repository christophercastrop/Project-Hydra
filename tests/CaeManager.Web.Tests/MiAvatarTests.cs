using Bunit;
using CaeManager.Application.Usuarios.Commands.ElegirAvatarPropio;
using CaeManager.Application.Usuarios.Queries.ObtenerAvatarPropio;
using CaeManager.Domain.Common;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Usuarios.Pages;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Página <c>/mi-avatar</c>: elegir un avatar del catálogo o volver a las iniciales, y el
/// rebote de la vista previa que confirma el guardado (decisión de producto del 2026-10-08:
/// sin emojis animados de terceros, solo gestos de CSS).
/// </summary>
public class MiAvatarTests : BunitContext
{
    private const string Rebote = "mi-emblema-vista-figura-rebota";
    private readonly MediatorFalso _mediador = new();

    private readonly RegistroQueCapturaTodo<MiAvatar> _registro = new();

    public MiAvatarTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        Services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        Services.AddSingleton<ILogger<MiAvatar>>(_registro);
        Services.AddScoped<ToastService>();
        Services.AddSingleton<IMediator>(_mediador);
        AddAuthorization().SetAuthorized("marta.ibarra@ejemplo.test");
    }

    [Fact]
    public async Task Guardar_envia_la_clave_elegida_y_hace_rebotar_la_vista_previa()
    {
        var cut = Render<MiAvatar>();
        cut.Find(".mi-emblema-vista-figura").ClassList.Should().NotContain(Rebote, "barrera: nada rebota antes de guardar");

        await cut.Find("input[name='mi-emblema-motivo'][value='buho']").ChangeAsync("buho");
        await cut.Find("input[name='mi-emblema-tono'][value='ambar']").ChangeAsync("ambar");
        await cut.Find(".mi-emblema-guardar").ClickAsync();

        _mediador.Elegidas.Should().Equal("buho-ambar");
        cut.Find(".mi-emblema-vista-figura").ClassList.Should().Contain(Rebote);
        cut.Find(".mi-emblema-vista .avatar-usuario").ClassList.Should().Contain("avatar-usuario-tono-ambar");
    }

    [Fact]
    public async Task Cambiar_la_eleccion_apaga_el_rebote_para_que_el_guardado_siguiente_vuelva_a_dispararlo()
    {
        var cut = Render<MiAvatar>();
        await cut.Find("input[name='mi-emblema-motivo'][value='buho']").ChangeAsync("buho");
        await cut.Find(".mi-emblema-guardar").ClickAsync();
        cut.Find(".mi-emblema-vista-figura").ClassList.Should().Contain(Rebote, "barrera: el primer guardado rebota");

        await cut.Find("input[name='mi-emblema-tono'][value='verde']").ChangeAsync("verde");

        cut.Find(".mi-emblema-vista-figura").ClassList.Should().NotContain(Rebote);
    }

    [Fact]
    public async Task Si_el_guardado_falla_la_vista_previa_no_rebota()
    {
        _mediador.ResultadoDeElegir = Result.Fallo(Error.Crear("Avatar.NoGuardado", "No pudimos guardar tu avatar."));
        var cut = Render<MiAvatar>();

        await cut.Find("input[name='mi-emblema-motivo'][value='buho']").ChangeAsync("buho");
        await cut.Find(".mi-emblema-guardar").ClickAsync();

        _mediador.Elegidas.Should().HaveCount(1, "barrera: el guardado se intentó");
        cut.Find(".mi-emblema-vista-figura").ClassList.Should().NotContain(Rebote);
    }

    [Fact]
    public async Task Usar_mis_iniciales_quita_el_avatar_guardado()
    {
        _mediador.AvatarGuardado = "zorro-verde";
        var cut = Render<MiAvatar>();
        cut.Find(".mi-emblema-vista .avatar-usuario").ClassList.Should().Contain("avatar-usuario-tono-verde", "barrera: parte con avatar");

        await cut.Find(".mi-emblema-iniciales").ClickAsync();

        _mediador.Elegidas.Should().Equal((string?)null);
        cut.FindAll(".mi-emblema-vista .avatar-usuario-glifo").Should().BeEmpty();
    }

    // ---------- Estados de la pantalla (revisión de Design, 2026-10-17, §B) ----------

    [Fact]
    public async Task Guardar_solo_se_activa_con_cambios_y_una_linea_dice_si_los_hay()
    {
        _mediador.AvatarGuardado = "zorro-verde";
        var cut = Render<MiAvatar>();

        cut.Find(".mi-emblema-guardar").HasAttribute("disabled").Should().BeTrue("sin cambios no hay nada que guardar");
        cut.Find(".mi-emblema-estado").TextContent.Trim().Should().Be("Sin cambios");

        await cut.Find("input[name='mi-emblema-tono'][value='ambar']").ChangeAsync("ambar");

        cut.Find(".mi-emblema-guardar").HasAttribute("disabled").Should().BeFalse();
        cut.Find(".mi-emblema-estado").TextContent.Trim().Should().Be("Cambios sin guardar");

        await cut.Find(".mi-emblema-guardar").ClickAsync();

        cut.Find(".mi-emblema-guardar").HasAttribute("disabled").Should().BeTrue("lo guardado ya es lo elegido");
        cut.Find(".mi-emblema-estado").TextContent.Trim().Should().Be("Sin cambios");
    }

    [Fact]
    public void Sin_avatar_elegido_la_pantalla_lo_dice_y_no_ofrece_guardar_ni_volver_a_las_iniciales()
    {
        var cut = Render<MiAvatar>();

        cut.Find(".mi-emblema-vista-descripcion").TextContent.Trim().Should().Be("Aún no has elegido avatar: te ven con tus iniciales.");
        cut.Find(".mi-emblema-guardar").HasAttribute("disabled").Should().BeTrue();
        cut.Find(".mi-emblema-iniciales").HasAttribute("disabled").Should().BeTrue("ya se muestra con sus iniciales");
        cut.FindAll("input[name='mi-emblema-motivo']:checked").Should().BeEmpty("no hay animal marcado");
    }

    [Fact]
    public void Volver_a_mis_iniciales_es_un_boton_de_texto_fuera_de_la_barra_de_guardar()
    {
        _mediador.AvatarGuardado = "zorro-verde";
        var cut = Render<MiAvatar>();

        var iniciales = cut.Find(".mi-emblema-iniciales");
        iniciales.TextContent.Trim().Should().Be("Volver a mis iniciales");
        iniciales.ClassList.Should().Contain("boton-fantasma", "es la salida, no una acción par de «Guardar avatar»");
        iniciales.Closest(".mi-emblema-acciones").Should().BeNull("la barra fija de móvil lleva solo «Guardar avatar»");
        cut.Find(".mi-emblema-acciones .mi-emblema-guardar").ClassList.Should().Contain("boton-primario");
    }

    [Fact]
    public void Mientras_carga_ensena_un_esqueleto_con_la_forma_de_la_pantalla()
    {
        _mediador.Carga = new TaskCompletionSource<string?>();
        var cut = Render<MiAvatar>();

        var esqueleto = cut.Find(".mi-emblema-esqueleto");
        esqueleto.GetAttribute("aria-busy").Should().Be("true");
        esqueleto.QuerySelectorAll(".mi-emblema-esqueleto-celda").Should().HaveCount(16, "una rejilla de muestra, no un genérico de filas");
        cut.FindAll(".mi-emblema-guardar").Should().BeEmpty();

        _mediador.Carga.SetResult("buho-ambar");
        cut.WaitForAssertion(() => cut.Find(".mi-emblema-vista .avatar-usuario").ClassList.Should().Contain("avatar-usuario-tono-ambar"));
        cut.FindAll(".mi-emblema-esqueleto").Should().BeEmpty();
    }

    [Fact]
    public async Task Si_la_carga_falla_deja_el_aviso_con_Reintentar_y_al_pulsarlo_vuelve_a_leer()
    {
        _mediador.FallosDeCarga = 1;
        var cut = Render<MiAvatar>();

        cut.Find("[role=alert]").TextContent.Should().Contain("No pudimos cargar tu avatar");
        cut.FindAll(".mi-emblema-guardar").Should().BeEmpty("sin saber qué hay guardado no se ofrece guardar");
        var reintentar = cut.FindAll("[role=alert] button").Should().ContainSingle().Subject;
        reintentar.TextContent.Trim().Should().Be("Reintentar");

        await reintentar.ClickAsync();

        cut.FindAll("[role=alert]").Should().BeEmpty();
        cut.Find(".mi-emblema-guardar").Should().NotBeNull("la pantalla carga con normalidad");
        _registro.DebeRegistrarDiagnostico("No se pudo cargar el avatar de la cuenta", nameof(InvalidOperationException));
    }

    [Fact]
    public async Task Guardando_el_boton_gira_con_su_texto_y_la_rejilla_y_los_tonos_quedan_bloqueados()
    {
        var pendiente = new TaskCompletionSource<Result>();
        _mediador.Guardado = pendiente;
        var cut = Render<MiAvatar>();
        await cut.Find("input[name='mi-emblema-motivo'][value='buho']").ChangeAsync("buho");

        var primeraAccion = cut.Find(".mi-emblema-guardar").ClickAsync();
        await cut.WaitForElementAsync(".mi-emblema-guardar .boton-spinner");

        var boton = cut.Find(".mi-emblema-guardar");
        boton.TextContent.Trim().Should().Be("Guardando…");
        boton.QuerySelector(".boton-spinner").Should().NotBeNull();
        boton.HasAttribute("disabled").Should().BeTrue();
        cut.FindAll("fieldset.mi-emblema-grupo").Should().OnlyContain(f => f.HasAttribute("disabled"), "rejilla y tonos bloqueados hasta que responde");
        cut.Find(".mi-emblema-iniciales").HasAttribute("disabled").Should().BeTrue();

        pendiente.SetResult(Result.Exito());
        await primeraAccion;
        cut.WaitForAssertion(() => cut.Find(".mi-emblema-guardar").TextContent.Trim().Should().Be("Guardar avatar"));
        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle().Which.Tono.Should().Be(TonoToast.Exito);
    }

    [Fact]
    public async Task Si_guardar_falla_el_toast_de_error_ofrece_Reintentar_que_repite_el_guardado()
    {
        _mediador.ResultadoDeElegir = Result.Fallo(Error.Crear("Avatar.NoGuardado", "No pudimos guardar tu avatar."));
        var cut = Render<MiAvatar>();
        await cut.Find("input[name='mi-emblema-motivo'][value='buho']").ChangeAsync("buho");
        await cut.Find(".mi-emblema-guardar").ClickAsync();

        var toasts = Services.GetRequiredService<ToastService>();
        var aviso = toasts.Mensajes.Should().ContainSingle().Subject;
        aviso.Tono.Should().Be(TonoToast.Error);
        aviso.Mensaje.Should().Be("No pudimos guardar tu avatar.");
        aviso.TextoAccion.Should().Be("Reintentar");
        cut.Find(".mi-emblema-estado").TextContent.Trim().Should().Be("Cambios sin guardar", "lo elegido no se pierde");

        _mediador.ResultadoDeElegir = Result.Exito();
        await cut.InvokeAsync(() => toasts.EjecutarAccionAsync(aviso.Id));

        _mediador.Elegidas.Should().Equal("buho-azul", "buho-azul");
        cut.Find(".mi-emblema-vista-figura").ClassList.Should().Contain(Rebote);
        cut.Find(".mi-emblema-estado").TextContent.Trim().Should().Be("Sin cambios");
    }

    [Fact]
    public async Task Si_guardar_lanza_una_excepcion_tambien_se_avisa_con_Reintentar_en_vez_de_romper_la_pagina()
    {
        _mediador.ExcepcionAlElegir = true;
        var cut = Render<MiAvatar>();
        await cut.Find("input[name='mi-emblema-motivo'][value='buho']").ChangeAsync("buho");

        await cut.Find(".mi-emblema-guardar").ClickAsync();

        var aviso = Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle().Subject;
        aviso.Tono.Should().Be(TonoToast.Error);
        aviso.Mensaje.Should().Be("No pudimos guardar el avatar. Vuelve a intentarlo.");
        aviso.TextoAccion.Should().Be("Reintentar");
        cut.FindAll(".mi-emblema-guardar").Should().ContainSingle("la pantalla sigue en pie");
        _registro.DebeRegistrarDiagnostico("No se pudo guardar el avatar de la cuenta", nameof(InvalidOperationException));
    }

    // ---------- 1:1 con el export de Design (§B, DDL-083): textos, vista previa en contexto, medidas ----------

    [Fact]
    public void Los_textos_y_las_leyendas_son_los_del_export_de_Design()
    {
        var cut = Render<MiAvatar>();

        cut.FindAll(".mi-emblema-leyenda").Select(l => l.TextContent.Trim()).Should().Equal("Animal", "Tono");
        cut.Markup.Should().Contain("Elige un animal y un tono para que te reconozcan en listados, historiales y en tu menú de cuenta. Si no eliges ninguno, se muestran tus iniciales.");
        cut.Find("aside.mi-emblema-vista").GetAttribute("aria-label").Should().Be("Vista previa");
        cut.Find(".mi-emblema-vista-rotulo").TextContent.Trim().Should().Be("Así te verán");
        cut.FindAll(".mi-emblema-opcion-tono span:not(.avatar-usuario):not(.avatar-usuario-glifo)").Select(s => s.TextContent.Trim())
            .Should().Equal("Azul", "Verde", "Ámbar", "Neutro");
    }

    [Fact]
    public void La_vista_previa_ensena_el_avatar_donde_se_va_a_ver_en_la_fila_y_en_el_historial()
    {
        _mediador.AvatarGuardado = "zorro-verde";
        var cut = Render<MiAvatar>();

        cut.Find(".mi-emblema-vista-descripcion").TextContent.Trim().Should().Be("Vista previa");
        var contextos = cut.FindAll(".mi-emblema-contexto");
        contextos.Select(c => c.QuerySelector(".mi-emblema-contexto-rotulo")!.TextContent.Trim()).Should().Equal("Fila", "Historial");
        contextos[0].QuerySelector(".avatar-usuario")!.ClassList.Should().Contain("avatar-usuario-pequeno", "24 px en la fila");
        contextos[1].QuerySelector(".avatar-usuario")!.ClassList.Should().NotContain(c => c == "avatar-usuario-pequeno" || c == "avatar-usuario-grande", "32 px en el historial");
        contextos[1].TextContent.Should().Contain("validó un documento");
        contextos.Should().OnlyContain(c => c.QuerySelector(".avatar-usuario-tono-verde") != null, "los dos contextos enseñan lo elegido");
    }

    [Fact]
    public async Task Quitar_el_avatar_avisa_con_el_texto_del_export()
    {
        _mediador.AvatarGuardado = "zorro-verde";
        var cut = Render<MiAvatar>();

        await cut.Find(".mi-emblema-iniciales").ClickAsync();

        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle().Which.Mensaje.Should().Be("Vuelves a verte con tus iniciales.");
        cut.Find(".mi-emblema-vista-descripcion").TextContent.Trim().Should().Be("Con tus iniciales");
    }

    [Fact]
    public void La_hoja_de_estilos_fija_la_rejilla_de_8_columnas_de_52_px_6_en_movil_y_la_barra_fija_de_48_px()
    {
        var css = File.ReadAllText(Path.Combine(RaizWeb(), "Features", "Usuarios", "Pages", "MiAvatar.razor.css"));

        css.Should().Contain("grid-template-columns: repeat(8, 52px)");
        css.Should().Contain("grid-template-columns: minmax(0, 1fr) 300px", "la vista previa es una columna fija de 300 px");
        var movil = css[css.IndexOf("@media (max-width: 767px)", StringComparison.Ordinal)..];
        movil.Should().Contain("repeat(6, minmax(44px, 1fr))");
        movil.Should().MatchRegex(@"\.mi-emblema-acciones\s*\{[^}]*position:\s*fixed");
        movil.Should().MatchRegex(@"\.mi-emblema-guardar\s*\{[^}]*height:\s*48px");
    }

    private static string RaizWeb()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "CaeManager.Web")))
            dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new InvalidOperationException("Sin raíz del repositorio."), "src", "CaeManager.Web");
    }

    private sealed class MediatorFalso : IMediator
    {
        public string? AvatarGuardado { get; set; }
        public Result ResultadoDeElegir { get; set; } = Result.Exito();
        public List<string?> Elegidas { get; } = [];

        /// <summary>Si se informa, la lectura del avatar no termina hasta que el test la resuelve.</summary>
        public TaskCompletionSource<string?>? Carga { get; set; }

        /// <summary>Cuántas lecturas del avatar fallan antes de funcionar.</summary>
        public int FallosDeCarga { get; set; }

        /// <summary>Si se informa, el guardado no termina hasta que el test lo resuelve.</summary>
        public TaskCompletionSource<Result>? Guardado { get; set; }

        public bool ExcepcionAlElegir { get; set; }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            switch (request)
            {
                case ObtenerAvatarPropioQuery when Carga is not null:
                    return (Task<TResponse>)(object)Carga.Task;
                case ObtenerAvatarPropioQuery when FallosDeCarga > 0:
                    FallosDeCarga--;
                    return Task.FromException<TResponse>(new InvalidOperationException("persona@ejemplo.test"));
                case ElegirAvatarPropioCommand elegir when Guardado is not null:
                    Elegidas.Add(elegir.Clave);
                    return (Task<TResponse>)(object)Guardado.Task;
                case ElegirAvatarPropioCommand when ExcepcionAlElegir:
                    return Task.FromException<TResponse>(new InvalidOperationException("persona@ejemplo.test"));
            }

            object? respuesta = request switch
            {
                ObtenerAvatarPropioQuery => AvatarGuardado,
                ElegirAvatarPropioCommand elegir => Elegir(elegir),
                _ => throw new NotSupportedException(request.GetType().Name),
            };
            return Task.FromResult((TResponse)respuesta!);
        }

        private Result Elegir(ElegirAvatarPropioCommand comando)
        {
            Elegidas.Add(comando.Clave);
            return ResultadoDeElegir;
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }
}
