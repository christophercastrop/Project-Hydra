using Bunit;
using CaeManager.Application.Usuarios;
using CaeManager.Application.Usuarios.Commands.CambiarActivacionUsuario;
using CaeManager.Application.Usuarios.Commands.DesbloquearCuentaUsuario;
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
            .Should().Contain("Bloqueada temporalmente").And.NotContain("Desactivado");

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

    private void SembrarBloqueada(string rolDeAnder, DateTimeOffset? hasta = null)
    {
        var ander = Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia");
        ander.LockoutEnd = hasta ?? DateTimeOffset.UtcNow.AddMinutes(15);
        Sembrar((Cuenta(MartaId, "marta.r@talveg.es", "Marta Rodríguez"), RolesIdentidad.Administrador), (ander, rolDeAnder));
    }

    [Fact]
    public async Task Desbloquear_levanta_el_bloqueo_temporal_y_la_fila_vuelve_a_Activo()
    {
        SembrarBloqueada(RolesIdentidad.Consulta);
        var sello = _identidad.Cuentas[AnderId].SecurityStamp;
        var cut = Renderizar();

        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Desbloquear");

        _mediador.Enviadas.OfType<DesbloquearCuentaUsuarioCommand>().Should().ContainSingle().Which.UsuarioId.Should().Be(AnderId);
        _mediador.Enviadas.OfType<CambiarActivacionUsuarioCommand>().Should().BeEmpty("desbloquear no es reactivar");
        _identidad.Cuentas[AnderId].LockoutEnd.Should().BeNull();
        _identidad.Cuentas[AnderId].SecurityStamp.Should().Be(sello, "el bloqueo temporal no cortó ninguna sesión");
        cut.WaitForAssertion(() => Celdas(Fila(cut, "a.beitia@talveg.es"))[3].TextContent
            .Should().Contain("Activo").And.NotContain("Bloqueada"));
        _toasts.Mensajes.Should().ContainSingle().Which.Mensaje.Should().Contain("Ander Beitia");
    }

    /// <summary>La lista se cargó con el bloqueo vigente y, al pulsar, otra persona ya desactivó la cuenta.</summary>
    [Fact]
    public async Task Desbloquear_una_cuenta_que_entretanto_se_desactivo_no_la_reactiva()
    {
        SembrarBloqueada(RolesIdentidad.Consulta);
        var cut = Renderizar();
        await AbrirMenuAsync(cut, "a.beitia@talveg.es");
        _identidad.Cuentas[AnderId].Desactivar();

        await Fila(cut, "a.beitia@talveg.es").QuerySelectorAll(".menu-acciones-item")
            .Single(b => b.TextContent.Trim() == "Desbloquear").ClickAsync(new());

        _identidad.Cuentas[AnderId].EstaDesactivada(DateTimeOffset.UtcNow).Should().BeTrue();
        cut.WaitForAssertion(() => Celdas(Fila(cut, "a.beitia@talveg.es"))[3].TextContent.Should().Contain("Desactivado"));
    }

    [Fact]
    public async Task Si_la_cuenta_cambia_mientras_se_desbloquea_se_avisa_y_se_recarga_la_lista()
    {
        SembrarBloqueada(RolesIdentidad.Consulta);
        var cut = Renderizar();
        await AbrirMenuAsync(cut, "a.beitia@talveg.es");
        _fuente.FalloAlDesbloquear = AutoridadSobreCuentas.CuentaCambioMientrasDesbloqueabas;
        _identidad.Cuentas[AnderId].NombreCompleto = "Ander Beitia Olmo";

        await Fila(cut, "a.beitia@talveg.es").QuerySelectorAll(".menu-acciones-item")
            .Single(b => b.TextContent.Trim() == "Desbloquear").ClickAsync(new());

        _toasts.Mensajes.Should().ContainSingle().Which.Mensaje
            .Should().Contain(AutoridadSobreCuentas.CuentaCambioMientrasDesbloqueabas.Mensaje);
        cut.WaitForAssertion(() => Fila(cut, "a.beitia@talveg.es").TextContent.Should().Contain("Ander Beitia Olmo"));
    }

    [Fact]
    public async Task Una_cuenta_pendiente_de_activar_y_bloqueada_lo_dice_en_la_lista_y_en_la_ficha()
    {
        SembrarBloqueada(RolesIdentidad.Consulta);
        _identidad.Cuentas[AnderId].PasswordHash = null;
        var cut = Renderizar();

        Celdas(Fila(cut, "a.beitia@talveg.es"))[3].TextContent
            .Should().Contain("Bloqueada temporalmente").And.Contain("Pendiente de activar");

        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Editar");

        cut.WaitForAssertion(() => cut.Find(".drawer-titulos [data-pieza=pastilla]").TextContent.Trim()
            .Should().Be("Bloqueada temporalmente"));
    }

    [Fact]
    public async Task La_cuenta_de_un_Operador_Delegado_no_se_pinta_bloqueada_ni_ofrece_Desbloquear()
    {
        SembrarBloqueada(RolesIdentidad.GestorCae);
        _fuente.RolesDelegados = _ => new Dictionary<Guid, string> { [AnderId] = RolesIdentidad.GestorCae };
        var cut = Renderizar();
        await AbrirMenuAsync(cut, "a.beitia@talveg.es");

        Fila(cut, "a.beitia@talveg.es").TextContent.Should().NotContain("Bloqueada temporalmente").And.NotContain("Desbloquear");
    }

    [Fact]
    public void Reactivar_deshace_una_desactivacion_y_no_levanta_un_bloqueo_temporal()
    {
        var hasta = DateTimeOffset.UtcNow.AddMinutes(15);
        var bloqueada = Cuenta(AnderId, "a.beitia@talveg.es", "Ander Beitia");
        bloqueada.LockoutEnd = hasta;

        bloqueada.Reactivar();
        bloqueada.LockoutEnd.Should().Be(hasta, "levantarlo tiene su propia autorización y su fila de auditoría");
        bloqueada.ClavesApiValidasDesdeUtc.Should().BeNull();

        bloqueada.Desactivar();
        bloqueada.Reactivar();
        bloqueada.LockoutEnd.Should().BeNull();
        bloqueada.FechaBajaUtc.Should().BeNull();
        bloqueada.ClavesApiValidasDesdeUtc.Should().NotBeNull();
    }

    [Theory]
    [InlineData(RolesIdentidad.Administrador, RolesIdentidad.Administrador, true)]
    [InlineData(RolesIdentidad.DireccionCae, RolesIdentidad.Administrador, false)]
    [InlineData(RolesIdentidad.DireccionCae, RolesIdentidad.GestorCae, true)]
    public async Task Desbloquear_solo_se_ofrece_a_quien_puede(string rolActor, string rolBloqueada, bool seOfrece)
    {
        SembrarBloqueada(rolBloqueada);
        var cut = Renderizar(rolActor: rolActor);
        await AbrirMenuAsync(cut, "a.beitia@talveg.es");

        Fila(cut, "a.beitia@talveg.es").QuerySelectorAll(".menu-acciones-item").Select(b => b.TextContent.Trim())
            .Contains("Desbloquear").Should().Be(seOfrece);
    }

    [Fact]
    public async Task Ni_la_propia_cuenta_ni_un_bloqueo_vencido_ofrecen_Desbloquear()
    {
        SembrarBloqueada(RolesIdentidad.Consulta, hasta: DateTimeOffset.UtcNow.AddMinutes(-1));
        _identidad.Cuentas[MartaId].LockoutEnd = DateTimeOffset.UtcNow.AddMinutes(15);
        var cut = Renderizar(actorId: MartaId);

        Celdas(Fila(cut, "marta.r@talveg.es"))[3].TextContent.Should().Contain("Bloqueada temporalmente");
        Celdas(Fila(cut, "a.beitia@talveg.es"))[3].TextContent.Should().Contain("Activo").And.NotContain("Bloqueada");
        foreach (var correo in new[] { "marta.r@talveg.es", "a.beitia@talveg.es" })
        {
            await AbrirMenuAsync(cut, correo);
            Fila(cut, correo).QuerySelectorAll(".menu-acciones-item").Select(b => b.TextContent.Trim())
                .Should().NotContain("Desbloquear");
        }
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
