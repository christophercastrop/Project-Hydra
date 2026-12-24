using Bunit;
using CaeManager.Web.Components.DesignSystem;
using FluentAssertions;
using RolesIdentidad = CaeManager.Infrastructure.Identity.Roles;

namespace CaeManager.Web.Tests;

/// <summary>
/// La ficha de una cuenta sin rol: abre sin ninguno elegido y no guarda hasta
/// que quien la edita elige uno.
/// </summary>
public partial class UsuariosGen2Tests
{
    [Fact]
    public async Task Guardar_una_cuenta_sin_rol_exige_elegirlo_y_no_concede_ninguno()
    {
        SembrarAnderSinRol();

        var cut = Renderizar();
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Editar");

        CampoPorEtiqueta(cut, "Rol").GetAttribute("value").Should().BeEmpty("no hay ningún rol preseleccionado");
        OpcionesDeRol(cut).Should().Contain(string.Empty).And.Contain(RolesIdentidad.Consulta);
        var formulario = cut.FindComponent<DrawerFormulario>();
        formulario.Instance.HayErroresDeCampo.Should().BeFalse("al abrir todavía no hay nada que corregir");

        await EscribirAsync(cut, "Nombre completo", "Ander Beitia Zabala");
        await GuardarAsync(cut);

        formulario.Instance.HayErroresDeCampo.Should().BeTrue(
            "el formulario necesita saber del error de campo para llevar el foco a él y no cerrarse al pulsar fuera");
        cut.Find(".drawer-cuerpo .campo-mensaje-error").TextContent.Should().Contain("Elige uno antes de guardar");
        CampoPorEtiqueta(cut, "Rol").GetAttribute("aria-invalid").Should().Be("true");
        cut.FindAll(".drawer-panel").Should().NotBeEmpty("el formulario sigue abierto");
        _identidad.Asignaciones.Should().BeEmpty();
        _identidad.RolesPorCuenta[AnderId].Should().BeEmpty();
        _identidad.Actualizadas.Should().BeEmpty("no se envía nada a medias");
    }

    [Fact]
    public async Task El_rol_elegido_para_una_cuenta_sin_rol_es_el_que_se_concede()
    {
        SembrarAnderSinRol();

        var cut = Renderizar();
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Editar");
        await GuardarAsync(cut);
        await CampoPorEtiqueta(cut, "Rol").ChangeAsync(new() { Value = RolesIdentidad.CoordinadorCae });

        cut.FindAll(".drawer-cuerpo .campo-mensaje-error").Should().BeEmpty("al elegir, el mensaje se retira");

        await GuardarAsync(cut);

        _identidad.RolesPorCuenta[AnderId].Should().Equal(RolesIdentidad.CoordinadorCae);
    }

    [Fact]
    public async Task La_ficha_de_una_cuenta_con_rol_abre_con_el_suyo_y_sin_opcion_vacia()
    {
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia"), RolesIdentidad.CoordinadorCae));

        var cut = Renderizar();
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Editar");

        CampoPorEtiqueta(cut, "Rol").GetAttribute("value").Should().Be(RolesIdentidad.CoordinadorCae);
        OpcionesDeRol(cut).Should().NotContain(string.Empty);
    }

    private void SembrarAnderSinRol()
    {
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia"), RolesIdentidad.Consulta));
        _identidad.RolesPorCuenta[AnderId] = [];
    }
}
