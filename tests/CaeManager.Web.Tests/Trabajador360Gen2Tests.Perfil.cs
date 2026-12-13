using Bunit;
using CaeManager.Application.Inbound.CatalogoBase.Queries;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.TieneContratoAccesoVinculado;
using CaeManager.Application.Inbound.PerfilesTrabajador.Commands.DeclararPerfilTrabajador;
using CaeManager.Application.Inbound.PerfilesTrabajador.Queries;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.PerfilesTrabajador;
using CaeManager.Web.Features.Inbound;
using CaeManager.Web.Features.Inbound.TenantTec.Components;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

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
        alta.Should().BeEquivalentTo(new DeclararPerfilTrabajadorCommand(id, "montador", ["soldadura"], ["polvo"], "01234567890123"));
        panel.Markup.Should().Contain("Vigente desde el 08/12/2026").And.Contain("Soldadura").And.Contain("Polvo")
            .And.NotContain("01234567890123");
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
        panel.Markup.Should().Contain("montador").And.Contain("Entra en vigor mañana, 09/12/2026").And.Contain("soldador");
        await PulsarPerfil(panel, "Editar el perfil del trabajador");
        panel.Find("[data-campo=puesto]").GetAttribute("value").Should().Be("soldador");
        await panel.Find("[data-campo=puesto]").InputAsync(new ChangeEventArgs { Value = "electricista" });
        await panel.Find("[value=polvo]").ChangeAsync(new ChangeEventArgs { Value = false });
        await panel.Find("[data-campo=convenio]").InputAsync(new ChangeEventArgs { Value = "98765432101234" });
        await PulsarPerfil(panel, "Guardar el perfil del trabajador");
        var primero = mediador.Enviadas.OfType<DeclararPerfilTrabajadorCommand>().Should().ContainSingle().Which;
        primero.Version.Should().Be(manana.Version);
        panel.Markup.Should().Contain("gruista").And.Contain("Otra persona");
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
