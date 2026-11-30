using System.Security.Claims;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Tope de circuitos vivos por usuario (<see cref="LimiteCircuitosPorUsuarioHandler"/>): el circuito que pasa del
/// tope se rechaza al abrirse, el de otro usuario no, y cerrar uno admitido libera hueco. El handler no usa el
/// <c>Circuit</c> (su constructor es interno del framework), así que se pasa nulo.
/// </summary>
public class LimiteCircuitosPorUsuarioTests
{
    private readonly RegistroCircuitosPorUsuario _registro = new();
    private static readonly Guid UsuarioA = Guid.Parse("0f0f0f0f-0000-0000-0000-00000000000a");
    private static readonly Guid UsuarioB = Guid.Parse("0f0f0f0f-0000-0000-0000-00000000000b");

    [Fact]
    public async Task El_circuito_que_pasa_del_tope_del_mismo_usuario_se_rechaza()
    {
        await AbrirAsync(Principal(UsuarioA));
        await AbrirAsync(Principal(UsuarioA));

        var tercero = () => AbrirAsync(Principal(UsuarioA));

        await tercero.Should().ThrowAsync<LimiteCircuitosExcedidoException>();
        _registro.Abiertos(Clave(UsuarioA)).Should().Be(2, "el rechazado no se cuenta");
    }

    [Fact]
    public async Task El_tope_de_un_usuario_no_afecta_a_otro()
    {
        await AbrirAsync(Principal(UsuarioA));
        await AbrirAsync(Principal(UsuarioA));

        await AbrirAsync(Principal(UsuarioB));

        _registro.Abiertos(Clave(UsuarioB)).Should().Be(1);
    }

    [Fact]
    public async Task Cerrar_un_circuito_admitido_libera_hueco()
    {
        var primero = await AbrirAsync(Principal(UsuarioA));
        await AbrirAsync(Principal(UsuarioA));

        await primero.OnCircuitClosedAsync(null!, CancellationToken.None);
        primero.Dispose(); // el framework desecha el scope tras cerrar: no libera dos veces

        await AbrirAsync(Principal(UsuarioA));
        _registro.Abiertos(Clave(UsuarioA)).Should().Be(2);
    }

    [Fact]
    public async Task Cerrar_un_circuito_rechazado_no_libera_el_hueco_de_otro()
    {
        await AbrirAsync(Principal(UsuarioA));
        await AbrirAsync(Principal(UsuarioA));
        var rechazado = Handler(Principal(UsuarioA));
        await rechazado.Invoking(h => h.OnCircuitOpenedAsync(null!, CancellationToken.None))
            .Should().ThrowAsync<LimiteCircuitosExcedidoException>();

        // Se simula a mano lo que el framework hace al retirar el circuito cuya apertura falló: cerrarlo y desecharlo.
        await rechazado.OnCircuitClosedAsync(null!, CancellationToken.None);
        rechazado.Dispose();

        _registro.Abiertos(Clave(UsuarioA)).Should().Be(2);
    }

    [Fact]
    public async Task El_circuito_rechazado_descarta_su_actividad_entrante_y_el_admitido_no()
    {
        var admitido = await AbrirAsync(Principal(UsuarioA));
        await AbrirAsync(Principal(UsuarioA));
        var rechazado = Handler(Principal(UsuarioA));
        await rechazado.Invoking(h => h.OnCircuitOpenedAsync(null!, CancellationToken.None))
            .Should().ThrowAsync<LimiteCircuitosExcedidoException>();

        var llamadas = 0;
        Task Siguiente(Microsoft.AspNetCore.Components.Server.Circuits.CircuitInboundActivityContext _)
        {
            llamadas++;
            return Task.CompletedTask;
        }

        await rechazado.CreateInboundActivityHandler(Siguiente)(null!);
        llamadas.Should().Be(0, "una actualización de componentes enviada a mano tras el rechazo no debe pintar nada");

        await admitido.CreateInboundActivityHandler(Siguiente)(null!);
        llamadas.Should().Be(1);
    }

    [Fact]
    public async Task Desechar_el_scope_sin_cierre_libera_el_hueco()
    {
        var primero = await AbrirAsync(Principal(UsuarioA));

        primero.Dispose();

        _registro.Abiertos(Clave(UsuarioA)).Should().Be(0);
    }

    [Fact]
    public async Task El_tope_cuenta_por_el_Actor_real_aunque_opere_otro_Tenant_o_por_delegacion()
    {
        // Mismo Actor real con dos coordenadas de contexto distintas: un Tenant propio y un Workspace operativo
        // derivado con rol de cartera. Ninguna es autoridad para abrir un cupo nuevo.
        await AbrirAsync(Principal(UsuarioA, new Claim(TenantClaimsPrincipalFactory.TipoClaimTenantId, Guid.NewGuid().ToString())));
        await AbrirAsync(Principal(UsuarioA,
            new Claim(TenantClaimsPrincipalFactory.TipoClaimTenantId, Guid.NewGuid().ToString()),
            new Claim(RolEfectivoDelWorkspaceMiddleware.TipoClaimRolDeSesionOrigen, "Administrador")));

        var tercero = () => AbrirAsync(Principal(UsuarioA, new Claim(ClaimTypes.Role, "GestorCae")));

        await tercero.Should().ThrowAsync<LimiteCircuitosExcedidoException>();
    }

    [Fact]
    public async Task Un_circuito_sin_sesion_no_cuenta_contra_ningun_usuario()
    {
        for (var i = 0; i < 5; i++)
            await AbrirAsync(new ClaimsPrincipal(new ClaimsIdentity()));

        RegistroCircuitosPorUsuario.ClaveDelActorReal(new ClaimsPrincipal(new ClaimsIdentity())).Should().BeNull();
    }

    [Fact]
    public void Las_opciones_por_defecto_son_validas_y_rechazan_menos_conexiones_que_circuitos()
    {
        new OpcionesLimiteCircuitos().SonValidas().Should().BeTrue();
        new OpcionesLimiteCircuitos { CircuitosPorUsuario = 10, ConexionesSimultaneas = 9 }.SonValidas().Should().BeFalse();
        new OpcionesLimiteCircuitos { CircuitosPorUsuario = 0 }.SonValidas().Should().BeFalse();
        new OpcionesLimiteCircuitos { NegociacionesPorMinuto = 0 }.SonValidas().Should().BeFalse();
    }

    private async Task<LimiteCircuitosPorUsuarioHandler> AbrirAsync(ClaimsPrincipal principal)
    {
        var handler = Handler(principal);
        await handler.OnCircuitOpenedAsync(null!, CancellationToken.None);
        return handler;
    }

    private LimiteCircuitosPorUsuarioHandler Handler(ClaimsPrincipal principal) =>
        new(new EstadoFijo(principal), _registro,
            Options.Create(new OpcionesLimiteCircuitos { CircuitosPorUsuario = 2 }),
            NullLogger<LimiteCircuitosPorUsuarioHandler>.Instance);

    private static string Clave(Guid usuario) => usuario.ToString("N");

    private static ClaimsPrincipal Principal(Guid usuario, params Claim[] otros) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, usuario.ToString()), .. otros], "Identity.Application"));

    private sealed class EstadoFijo(ClaimsPrincipal principal) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(principal));
    }
}
