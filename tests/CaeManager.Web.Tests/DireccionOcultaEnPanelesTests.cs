using System.Globalization;
using Bunit;
using CaeManager.Application.Centros;
using CaeManager.Application.Clientes.Queries.ObtenerClientesParaSelector;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas.Commands.GuardarCredencialAccesoEmpresa;
using CaeManager.Application.Empresas.Queries.ObtenerClientesDeEmpresa;
using CaeManager.Application.Empresas.Queries.ObtenerCredencialAccesoEmpresa;
using CaeManager.Application.Empresas.Queries.ObtenerCredencialAccesoEmpresaSinContrasena;
using CaeManager.Application.Empresas.Queries.ObtenerCumplimientoEmpresa;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresaPorId;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresasParaSelector;
using CaeManager.Application.Subcontratas.Commands.GuardarCredencialAccesoSubcontrata;
using CaeManager.Application.Subcontratas.Queries.ObtenerCredencialAccesoSubcontrata;
using CaeManager.Application.Subcontratas.Queries.ObtenerCredencialAccesoSubcontrataSinContrasena;
using CaeManager.Application.Subcontratas.Queries.ObtenerSubcontrataPorId;
using CaeManager.Domain.Common;
using CaeManager.Domain.Subcontratas;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Empresas.Components;
using CaeManager.Web.Features.Subcontratas.Components;
using FluentAssertions;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CaeManager.Web.Tests;

/// <summary>
/// Edición de las credenciales de una Empresa y de una Subcontrata cuando la dirección guardada puede llevar un usuario o una
/// contraseña: la pantalla lo dice, no la borra por guardar otra cosa, deja quitarla a propósito y enseña el motivo si el
/// servidor rechaza la escrita.
/// </summary>
public class DireccionOcultaEnPanelesTests : BunitContext
{
    private readonly CultureInfo _culturaAnterior = CultureInfo.CurrentUICulture;

    protected override void Dispose(bool disposing)
    {
        CultureInfo.CurrentUICulture = _culturaAnterior;
        base.Dispose(disposing);
    }

    private const string Oculta = "https://usuario-ficticio:clave-ficticia@portal.example/acceso";
    private const string Motivo = "puede incluir un usuario o una contraseña";
    private static readonly Guid Id = Guid.NewGuid();

    private MediadorPorFuncion _mediador = null!;
    private bool _rechazaElValidador;
    private string? _direccionVisible;
    private TaskCompletionSource<Result>? _guardadoPendiente;

    private object Guardar() => _rechazaElValidador
        ? throw new ValidationException([new ValidationFailure("UrlAcceso", CredencialesEnUrl.MensajeDeRechazo)])
        : _guardadoPendiente is { } pendiente ? pendiente.Task : Result.Exito();

    private async Task<IRenderedComponent<IComponent>> EditarAsync(bool empresa)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        this.ConRolDeEscritura(Roles.GestorCae);
        Services.AddLocalization();
        _mediador = new MediadorPorFuncion(p => p switch
        {
            ObtenerEmpresaPorIdQuery => new EmpresaDetalleDto(Id, "Montajes Ebro S.L.", "B-50.123.456", DateTime.UtcNow, [], Guid.NewGuid()),
            ObtenerCumplimientoEmpresaQuery => 80,
            ObtenerClientesDeEmpresaQuery => (IReadOnlyList<ClienteDeEmpresaDto>)[],
            ObtenerClientesParaSelectorQuery => (IReadOnlyList<ClienteSelectorDto>)[],
            ObtenerEmpresasParaSelectorQuery => (IReadOnlyList<EmpresaSelectorDto>)[],
            ObtenerCredencialAccesoEmpresaSinContrasenaQuery =>
                new CredencialAccesoEmpresaSinContrasenaDto(_direccionVisible, null, "usuario", null) { UrlAccesoOculta = _direccionVisible is null },
            ObtenerCredencialAccesoEmpresaQuery => new CredencialAccesoEmpresaDto(Oculta, null, "usuario", "secreta", null),
            GuardarCredencialAccesoEmpresaCommand => Guardar(),
            ObtenerSubcontrataPorIdQuery => new SubcontrataDetalleDto(
                Id, "Pinturas Lauburu S.A.", "A-48.007.615", DateTime.UtcNow, [], [], Guid.NewGuid(), NivelServicioSubcontrata.Gestionada,
                Notas: null, NotaInternaVisible: true),
            ObtenerCredencialAccesoSubcontrataSinContrasenaQuery =>
                new CredencialAccesoSubcontrataSinContrasenaDto(_direccionVisible, null, "usuario", null) { UrlAccesoOculta = _direccionVisible is null },
            ObtenerCredencialAccesoSubcontrataQuery => new CredencialAccesoSubcontrataDto(Oculta, null, "usuario", "secreta", null),
            GuardarCredencialAccesoSubcontrataCommand => Guardar(),
            _ => throw new NotSupportedException($"Consulta no prevista en este test: {p.GetType().Name}.")
        });
        Services.AddScoped<IMediator>(_ => _mediador);
        Services.AddScoped<ToastService>();
        Services.TryAddScoped<ContextWorkspaceService>();

        IRenderedComponent<IComponent> cut = empresa
            ? Render<EmpresaWorkspacePanel>(p => p.Add(x => x.EntidadId, Id).Add(x => x.PestanaActiva, "informacion"))
            : Render<SubcontrataWorkspacePanel>(p => p.Add(x => x.EntidadId, Id).Add(x => x.PestanaActiva, "informacion"));
        await cut.Find(empresa ? "button[aria-label='Editar información de la empresa']" : "button[aria-label='Editar la información de la subcontrata']")
            .ClickAsync(new MouseEventArgs());
        return cut;
    }

    /// <summary>Al salir del campo, CampoTexto avisa sin esperar su retardo: es lo que pasa al pulsar «Guardar».</summary>
    private static async Task EscribirAsync(IRenderedComponent<IComponent> cut, string direccion)
    {
        var tecleo = cut.Find(".campo-con-boton input").InputAsync(direccion);
        await cut.Find(".campo-con-boton input").BlurAsync();
        await tecleo;
    }

    private static async Task EscribirContrasenaAsync(IRenderedComponent<IComponent> cut, string contrasena)
    {
        var tecleo = cut.Find("input[type=password]").InputAsync(contrasena);
        await cut.Find("input[type=password]").BlurAsync();
        await tecleo;
    }

    private static Task GuardarAsync(IRenderedComponent<IComponent> cut) =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() is "Guardar credenciales" or "Desar credencials").ClickAsync(new MouseEventArgs());

    /// <summary>Lo que consulta el aviso de salida del panel.</summary>
    private static bool HayCambiosSinGuardar(IRenderedComponent<IComponent> cut) =>
        cut.FindComponents<AvisoCambiosSinGuardar>().Any(a => a.Instance.HayCambios());

    private string? UltimaContrasenaEnviada() => _mediador.Enviadas.Last() switch
    {
        GuardarCredencialAccesoEmpresaCommand c => c.Contrasena,
        GuardarCredencialAccesoSubcontrataCommand c => c.Contrasena,
        var otra => throw new InvalidOperationException($"Lo último enviado no es un guardado: {otra.GetType().Name}.")
    };

    /// <summary>Lo que llega al servidor, igual para los dos Commands.</summary>
    private (string? Url, bool Cambiar) UltimoGuardado() => _mediador.Enviadas.Last() switch
    {
        GuardarCredencialAccesoEmpresaCommand c => (c.UrlAcceso, c.CambiarUrlAcceso),
        GuardarCredencialAccesoSubcontrataCommand c => (c.UrlAcceso, c.CambiarUrlAcceso),
        var otra => throw new InvalidOperationException($"Lo último enviado no es un guardado: {otra.GetType().Name}.")
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_la_direccion_oculta_dice_el_motivo_y_guardar_otra_cosa_no_la_toca(bool empresa)
    {
        var cut = await EditarAsync(empresa);

        cut.Find("[data-direccion-oculta]").TextContent.Should().Contain(Motivo);
        cut.Markup.Should().NotContain("clave-ficticia");

        await GuardarAsync(cut);

        UltimoGuardado().Should().Be((null, false));
        cut.FindAll("[data-direccion-oculta]").Should().ContainSingle("sigue guardada");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Escribir_solo_espacios_sin_marcar_quitar_no_la_borra(bool empresa)
    {
        var cut = await EditarAsync(empresa);

        await EscribirAsync(cut, "   ");
        await GuardarAsync(cut);

        UltimoGuardado().Should().Be((null, false));
        cut.FindAll("[data-direccion-oculta]").Should().ContainSingle("sigue guardada");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Lo_que_se_escribe_mientras_se_guarda_sigue_sin_guardar(bool empresa)
    {
        _guardadoPendiente = new TaskCompletionSource<Result>();
        var cut = await EditarAsync(empresa);
        await EscribirAsync(cut, "https://primera.example");
        await EscribirContrasenaAsync(cut, "primera-ficticia");

        var guardado = GuardarAsync(cut);
        await EscribirAsync(cut, "https://segunda.example");
        await EscribirContrasenaAsync(cut, "segunda-ficticia");
        await cut.InvokeAsync(() => _guardadoPendiente.SetResult(Result.Exito()));
        await guardado;

        UltimoGuardado().Should().Be(("https://primera.example", true));
        HayCambiosSinGuardar(cut).Should().BeTrue("la segunda dirección y la segunda contraseña no se han enviado");

        _guardadoPendiente = null;
        await GuardarAsync(cut);

        UltimoGuardado().Should().Be(("https://segunda.example", true));
        UltimaContrasenaEnviada().Should().Be("segunda-ficticia", "guardar la primera no borra la que se estaba escribiendo");
        HayCambiosSinGuardar(cut).Should().BeFalse("control: con todo enviado no queda nada pendiente");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Marcar_quitar_la_vacia_y_el_aviso_desaparece(bool empresa)
    {
        var cut = await EditarAsync(empresa);

        await cut.Find("[data-quitar-direccion]").ChangeAsync(true);
        await GuardarAsync(cut);

        UltimoGuardado().Should().Be((null, true));
        cut.FindAll("[data-direccion-oculta]").Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Escribir_otra_la_sustituye(bool empresa)
    {
        var cut = await EditarAsync(empresa);

        await EscribirAsync(cut, "https://nueva.example");
        await GuardarAsync(cut);

        UltimoGuardado().Should().Be(("https://nueva.example", true));
        cut.FindAll("[data-direccion-oculta]").Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_direccion_visible_se_vacia_borrando_el_campo_y_no_se_toca_si_no_cambia(bool empresa)
    {
        _direccionVisible = "https://portal.example";
        var cut = await EditarAsync(empresa);
        cut.FindAll("[data-direccion-oculta]").Should().BeEmpty();

        await GuardarAsync(cut);
        UltimoGuardado().Should().Be(("https://portal.example", false));

        await EscribirAsync(cut, string.Empty);
        await GuardarAsync(cut);
        UltimoGuardado().Should().Be((null, true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Si_el_servidor_rechaza_la_direccion_se_lee_el_motivo_y_no_un_error_generico(bool empresa)
    {
        _rechazaElValidador = true;
        var cut = await EditarAsync(empresa);

        await EscribirAsync(cut, Oculta);
        await GuardarAsync(cut);

        cut.Find(".alerta-formulario[role=alert]").TextContent.Should().Be(CredencialesEnUrl.MensajeDeRechazo);
        cut.FindAll("[data-direccion-oculta]").Should().ContainSingle("la rechazada no sustituye a la guardada");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task En_catalan_el_aviso_la_casilla_y_el_rechazo_se_leen_en_catalan(bool empresa)
    {
        _rechazaElValidador = true;
        var cut = await EditarAsync(empresa);
        CultureInfo.CurrentUICulture = new CultureInfo("ca-ES");

        await EscribirAsync(cut, Oculta);
        await GuardarAsync(cut);

        cut.Find(".alerta-formulario[role=alert]").TextContent.Should()
            .Be("L'adreça no pot portar usuari, contrasenya ni el signe «@». Escriu les credencials als seus camps.");
        cut.Find("[data-direccion-oculta]").TextContent.Should().Be("Hi ha una adreça desada que no mostrem perquè pot incloure un usuari o "
            + "una contrasenya. Es conserva si no n'escrius una altra ni la treus; per veure-la, copia-la.");
        cut.Find("label:has([data-quitar-direccion])").TextContent.Trim().Should().Be("Treure l'adreça desada");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_direccion_oculta_se_copia_desde_la_edicion_con_un_clic_por_la_lectura_registrada(bool empresa)
    {
        var cut = await EditarAsync(empresa);
        int Lecturas() => _mediador.Enviadas.Count(p => p is ObtenerCredencialAccesoEmpresaQuery or ObtenerCredencialAccesoSubcontrataQuery);
        Lecturas().Should().Be(0, "sin clic no se lee");

        await cut.Find(".campo-con-boton .boton-copiar").ClickAsync(new MouseEventArgs());

        Lecturas().Should().Be(1);
        JSInterop.Invocations.SelectMany(i => i.Arguments).Should().Contain(Oculta);
        cut.Markup.Should().NotContain("clave-ficticia", "copiarla no la pinta");
    }

    [Fact]
    public async Task La_direccion_oculta_de_una_Subcontrata_se_ve_tras_pulsar_Ver_credenciales()
    {
        var cut = await EditarAsync(empresa: false);
        await cut.FindAll("button").First(b => b.TextContent.Trim() == "Cancelar").ClickAsync(new MouseEventArgs());
        cut.Markup.Should().NotContain("clave-ficticia", "sin clic no se ve");

        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Ver credenciales").ClickAsync(new MouseEventArgs());

        cut.Markup.Should().Contain(Oculta);
    }
}
