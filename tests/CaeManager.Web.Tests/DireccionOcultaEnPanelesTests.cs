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
    private const string Oculta = "https://usuario-ficticio:clave-ficticia@portal.example/acceso";
    private const string Motivo = "puede incluir un usuario o una contraseña";
    private static readonly Guid Id = Guid.NewGuid();

    private MediadorPorFuncion _mediador = null!;
    private bool _rechazaElValidador;
    private string? _direccionVisible;

    private object Guardar() => _rechazaElValidador
        ? throw new ValidationException([new ValidationFailure("UrlAcceso", CredencialesEnUrl.MensajeDeRechazo)])
        : Result.Exito();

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
    private static void Escribir(IRenderedComponent<IComponent> cut, string direccion)
    {
        cut.Find(".campo-con-boton input").Input(direccion);
        cut.Find(".campo-con-boton input").Blur();
    }

    private static Task GuardarAsync(IRenderedComponent<IComponent> cut) =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Guardar credenciales").ClickAsync(new MouseEventArgs());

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
    public async Task Marcar_quitar_la_vacia_y_el_aviso_desaparece(bool empresa)
    {
        var cut = await EditarAsync(empresa);

        cut.Find("[data-quitar-direccion]").Change(true);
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

        Escribir(cut, "https://nueva.example");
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

        Escribir(cut, string.Empty);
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

        Escribir(cut, Oculta);
        await GuardarAsync(cut);

        cut.Find(".alerta-formulario[role=alert]").TextContent.Should().Be(CredencialesEnUrl.MensajeDeRechazo);
    }

    [Fact]
    public async Task La_direccion_oculta_de_una_Empresa_se_copia_con_un_clic_por_la_lectura_registrada()
    {
        var cut = await EditarAsync(empresa: true);
        _mediador.Enviadas.OfType<ObtenerCredencialAccesoEmpresaQuery>().Should().BeEmpty("sin clic no se lee");

        await cut.Find(".campo-con-boton .boton-copiar").ClickAsync(new MouseEventArgs());

        _mediador.Enviadas.OfType<ObtenerCredencialAccesoEmpresaQuery>().Should().ContainSingle();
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
