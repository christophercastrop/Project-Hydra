using Bunit;
using CaeManager.Application.Usuarios.Commands.CambiarActivacionUsuario;
using FluentAssertions;
using RolesIdentidad = CaeManager.Infrastructure.Identity.Roles;

namespace CaeManager.Web.Tests;

/// <summary>
/// Qué cuenta se pinta como desactivada: la desactivada a propósito, no la que
/// está bloqueada unos minutos por contraseñas fallidas.
/// </summary>
public partial class UsuariosGen2Tests
{
    [Fact]
    public async Task Una_cuenta_bloqueada_unos_minutos_sigue_activa_y_se_puede_desactivar()
    {
        var ander = Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia");
        ander.LockoutEnd = DateTimeOffset.UtcNow.AddMinutes(15);
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (ander, RolesIdentidad.Consulta));

        var cut = Renderizar();

        Celdas(Fila(cut, "a.beitia@talveg.es"))[3].TextContent
            .Should().Contain("Activo").And.NotContain("Desactivado");

        await AbrirMenuAsync(cut, "a.beitia@talveg.es");

        Fila(cut, "a.beitia@talveg.es").QuerySelectorAll(".menu-acciones-item")
            .Select(b => b.TextContent.Trim())
            .Should().Contain("Desactivar").And.NotContain("Reactivar");

        await Fila(cut, "a.beitia@talveg.es").QuerySelectorAll(".menu-acciones-item")
            .Single(b => b.TextContent.Trim() == "Desactivar").ClickAsync(new());
        await ConfirmarDesactivacionAsync(cut);

        _mediador.Enviadas.OfType<CambiarActivacionUsuarioCommand>()
            .Should().ContainSingle().Which.Activar.Should().BeFalse("se pide desactivar, no reactivar");
    }

    [Fact]
    public async Task Una_cuenta_desactivada_se_pinta_desactivada_y_ofrece_reactivarla()
    {
        Sembrar(
            (Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador),
            (Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia", activa: false), RolesIdentidad.Consulta));

        var cut = Renderizar();

        Celdas(Fila(cut, "a.beitia@talveg.es"))[3].TextContent.Should().Contain("Desactivado");

        await AbrirMenuAsync(cut, "a.beitia@talveg.es");

        Fila(cut, "a.beitia@talveg.es").QuerySelectorAll(".menu-acciones-item")
            .Select(b => b.TextContent.Trim())
            .Should().Contain("Reactivar").And.NotContain("Desactivar");
    }
}
