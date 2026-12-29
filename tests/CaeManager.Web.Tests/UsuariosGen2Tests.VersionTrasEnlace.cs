using Bunit;
using CaeManager.Web.Components.DesignSystem;
using FluentAssertions;

namespace CaeManager.Web.Tests;

public partial class UsuariosGen2Tests
{
    private IRenderedComponent<UsuariosControlados> RenderizarPendienteConRotacionDeVersion()
    {
        SembrarAdministradoraYPendiente();
        // El UserManager del arnés conserva la instancia. Simulamos el cambio de
        // ConcurrencyStamp que hace el almacén de Identity en cada UpdateAsync.
        _identidad.AlActualizar = usuario => usuario.ConcurrencyStamp = Guid.NewGuid().ToString();
        return Renderizar(actorId: MartaId);
    }

    private static async Task GenerarYCerrarEnlaceAsync(IRenderedComponent<UsuariosControlados> cut, bool reenviar = false)
    {
        if (reenviar)
            await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Reenviar correo de activación");
        else
            await cut.Find(".drawer-cuerpo .aviso-pendiente-activacion button").ClickAsync(new());
        cut.Find(".enlace-activacion").TextContent.Should().Contain("/cuenta/restablecer-contrasena");
        await cut.FindAll("[role=dialog] .modal-pie button").Single(b => b.TextContent.Trim() == "Cerrar").ClickAsync(new());
    }

    [Fact]
    public async Task Generar_enlace_permite_guardar_lo_ya_escrito_sin_reabrir_la_ficha()
    {
        var cut = RenderizarPendienteConRotacionDeVersion();
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Editar");
        await EscribirAsync(cut, "Nombre completo", "Ander Beitia Zabala");
        var anterior = _identidad.Cuentas[AnderId].ConcurrencyStamp;

        await GenerarYCerrarEnlaceAsync(cut);
        _identidad.Cuentas[AnderId].ConcurrencyStamp.Should().NotBe(anterior);
        await GuardarAsync(cut);

        _identidad.Cuentas[AnderId].NombreCompleto.Should().Be("Ander Beitia Zabala");
        cut.FindAll(".drawer-panel").Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Generar_enlace_no_oculta_una_escritura_ajena_antes_o_despues_del_sellado(bool antes)
    {
        var cut = RenderizarPendienteConRotacionDeVersion();
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Editar");
        await EscribirAsync(cut, "Nombre completo", "Ander Beitia Zabala");
        var cuenta = _identidad.Cuentas[AnderId];
        var token = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _identidad.TokenRetenido = token;

        if (antes) cuenta.ConcurrencyStamp = Guid.NewGuid().ToString();
        var emision = GenerarYCerrarEnlaceAsync(cut);
        cut.WaitForAssertion(() => _identidad.Actualizadas.Should().ContainSingle().Which.Should().Be(AnderId));
        // El sello ya se escribió, pero todavía no ha vuelto el enlace a la ficha.
        if (!antes) cuenta.ConcurrencyStamp = Guid.NewGuid().ToString();
        token.SetResult("token-de-prueba");
        await emision;
        await GuardarAsync(cut);

        cut.Find(".alerta-formulario").TextContent.Should().Contain("La cuenta ha cambiado");
        cuenta.NombreCompleto.Should().Be("Ander Beitia");
        _identidad.Actualizadas.Should().ContainSingle("solo se escribió el sello del enlace");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Generar_enlace_solo_permite_eliminar_si_la_fila_estaba_al_dia(bool filaAnterior, bool reenviar)
    {
        var cut = RenderizarPendienteConRotacionDeVersion();
        cut.WaitForAssertion(() => Filas(cut).Should().NotBeEmpty());
        if (filaAnterior) _identidad.Cuentas[AnderId].ConcurrencyStamp = Guid.NewGuid().ToString();
        // Al abrir la ficha se lee la versión vigente, aunque la fila siga desactualizada.
        if (!reenviar) await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Editar");
        await GenerarYCerrarEnlaceAsync(cut, reenviar);
        if (!reenviar)
            await cut.FindAll(".drawer-pie button").Single(b => b.TextContent.Trim() == "Cancelar").ClickAsync(new());
        await PulsarEnMenuAsync(cut, "a.beitia@talveg.es", "Eliminar");
        await cut.InvokeAsync(() => cut.FindComponents<DialogoConfirmacion>().Single(d => d.Instance.Visible).Instance.OnConfirmar.InvokeAsync());

        if (filaAnterior)
        {
            _identidad.Eliminadas.Should().BeEmpty();
            _toasts.Mensajes.Select(m => m.Mensaje).Should().ContainSingle(m => m.Contains("La cuenta ha cambiado"));
        }
        else
        {
            _identidad.Eliminadas.Should().Equal(AnderId);
        }
    }
}
