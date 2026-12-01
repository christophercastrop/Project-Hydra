using System.Security.Claims;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Tope de circuitos vivos por usuario (<see cref="AdmisionDelCircuito"/>, consultada por
/// <see cref="ProveedorAutenticacionRevalidada"/>). Cada circuito es un scope de DI propio, como el que crea
/// <c>CircuitFactory</c>, y se le instala el principal igual que <c>CircuitHost.SetCircuitUser</c>: por
/// <see cref="IHostEnvironmentAuthenticationStateProvider"/>. La primera instalación es el nacimiento del circuito
/// (<c>StartCircuit</c>/<c>ResumeCircuit</c>); las siguientes, reconexiones (<c>ConnectCircuit</c>). Ningún test envía
/// <c>UpdateRootComponents</c>: el tope tiene que actuar sin ella. Desechar el scope es retirar el circuito.
/// </summary>
public sealed class LimiteCircuitosPorUsuarioTests : IDisposable
{
    private const int Tope = 2;
    private static readonly Guid UsuarioA = Guid.Parse("0f0f0f0f-0000-0000-0000-00000000000a");
    private static readonly Guid UsuarioB = Guid.Parse("0f0f0f0f-0000-0000-0000-00000000000b");

    private readonly ServiceProvider _raiz;
    private readonly RegistroCircuitosPorUsuario _registro = new();
    private readonly List<IServiceScope> _circuitos = [];

    public LimiteCircuitosPorUsuarioTests()
    {
        var servicios = new ServiceCollection();
        servicios.AddLogging();
        servicios.AddHttpContextAccessor();
        servicios.AddSingleton(_registro);
        servicios.Configure<OpcionesLimiteCircuitos>(o => o.CircuitosPorUsuario = Tope);
        servicios.AddScoped<AdmisionDelCircuito>();
        servicios.AddScoped<AuthenticationStateProvider, ProveedorAutenticacionRevalidada>();
        _raiz = servicios.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [Fact]
    public void Un_circuito_que_nunca_envia_UpdateRootComponents_cuenta_al_nacer_y_el_que_pasa_del_tope_se_rechaza()
    {
        Nacer(Principal(UsuarioA));
        Nacer(Principal(UsuarioA));

        var tercero = () => Nacer(Principal(UsuarioA));

        tercero.Should().Throw<LimiteCircuitosExcedidoException>(
            "StartCircuit con \"[]\" no ejecuta ningún CircuitHandler; el tope tiene que actuar al instalar el principal");
        _registro.Abiertos(Clave(UsuarioA)).Should().Be(Tope, "el rechazado no se cuenta");
    }

    [Fact]
    public async Task El_circuito_rechazado_al_nacer_no_instala_el_principal()
    {
        Nacer(Principal(UsuarioA));
        Nacer(Principal(UsuarioA));
        var rechazado = NuevoCircuito();

        Instalar(rechazado, Principal(UsuarioA)).Invoking(a => a()).Should().Throw<LimiteCircuitosExcedidoException>();

        // ServerAuthenticationStateProvider lanza si nadie llegó a instalar estado: el rechazo ocurre antes.
        var proveedor = rechazado.ServiceProvider.GetRequiredService<AuthenticationStateProvider>();
        await proveedor.Invoking(p => p.GetAuthenticationStateAsync()).Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public void Un_circuito_huerfano_tras_ConnectCircuit_a_otro_circuito_sigue_contado_hasta_desecharse()
    {
        // Solo el proveedor, sin el filtro del hub: si S1, con C1, llegara a reconectarse a C0, C1 seguiría contado
        // (nunca fuera de la cuenta). Que S1 no pueda hacerlo, y que el hueco vuelva (y el filtro deseche el scope) cuando el framework no lo desecha, lo fija
        // FiltroCircuitosBlazorTests.
        var c0 = Nacer(Principal(UsuarioA));
        var c1 = Nacer(Principal(UsuarioA));
        Instalar(c0, Principal(UsuarioA))();

        _registro.Abiertos(Clave(UsuarioA)).Should().Be(2);
        ((Action)(() => Nacer(Principal(UsuarioA)))).Should().Throw<LimiteCircuitosExcedidoException>();

        c1.Dispose();
        _registro.Abiertos(Clave(UsuarioA)).Should().Be(1, "retirar el circuito, aunque sea tarde, libera su hueco");
    }

    [Fact]
    public async Task Reconectar_con_otro_Actor_real_deja_el_circuito_sin_sesion_y_no_lo_traspasa()
    {
        var circuito = Nacer(Principal(UsuarioA));

        Instalar(circuito, Principal(UsuarioB))();

        var proveedor = circuito.ServiceProvider.GetRequiredService<AuthenticationStateProvider>();
        var estado = await proveedor.GetAuthenticationStateAsync();
        estado.User.Identity?.IsAuthenticated.Should().BeFalse("B no hereda el circuito ni el estado que cargó A");
        ((ISesionDeCircuitoInvalidable)proveedor).SesionInvalidada.Should().BeTrue(
            "sin la marca, TenantActual y CurrentUserService recuperarían una identidad por el HttpContext");
        _registro.Abiertos(Clave(UsuarioA)).Should().Be(1, "sigue contado contra quien lo abrió hasta retirarse");
        _registro.Abiertos(Clave(UsuarioB)).Should().Be(0);

        circuito.Dispose();
        _registro.Abiertos(Clave(UsuarioA)).Should().Be(0);
    }

    [Fact]
    public async Task Reconectar_con_el_mismo_Actor_real_conserva_la_sesion_y_no_recuenta()
    {
        var circuito = Nacer(Principal(UsuarioA, new Claim(TenantClaimsPrincipalFactory.TipoClaimTenantId, Guid.NewGuid().ToString())));

        Instalar(circuito, Principal(UsuarioA))();

        var proveedor = circuito.ServiceProvider.GetRequiredService<AuthenticationStateProvider>();
        var estado = await proveedor.GetAuthenticationStateAsync();
        RegistroCircuitosPorUsuario.ClaveDelActorReal(estado.User).Should().Be(Clave(UsuarioA));
        ((ISesionDeCircuitoInvalidable)proveedor).SesionInvalidada.Should().BeFalse();
        _registro.Abiertos(Clave(UsuarioA)).Should().Be(1);
    }

    [Fact]
    public void Un_circuito_nacido_sin_sesion_que_se_reconecta_con_sesion_falla_cerrado()
    {
        var circuito = Nacer(new ClaimsPrincipal(new ClaimsIdentity()));

        Instalar(circuito, Principal(UsuarioA))();

        var proveedor = circuito.ServiceProvider.GetRequiredService<AuthenticationStateProvider>();
        ((ISesionDeCircuitoInvalidable)proveedor).SesionInvalidada.Should().BeTrue();
        _registro.Abiertos(Clave(UsuarioA)).Should().Be(0);
    }

    [Fact]
    public void Desechar_el_circuito_libera_su_hueco_una_sola_vez()
    {
        var primero = Nacer(Principal(UsuarioA));
        Nacer(Principal(UsuarioA));

        var admision = primero.ServiceProvider.GetRequiredService<AdmisionDelCircuito>();
        primero.Dispose();
        admision.Dispose();

        _registro.Abiertos(Clave(UsuarioA)).Should().Be(1, "un segundo desechado no libera el hueco de otro circuito");
        Nacer(Principal(UsuarioA));
        _registro.Abiertos(Clave(UsuarioA)).Should().Be(2);
    }

    [Fact]
    public async Task Cerrar_el_circuito_libera_el_hueco_aunque_su_scope_no_llegue_a_desecharse()
    {
        // OnCircuitClosedAsync corre antes del desechado del scope, que se detiene en el primer servicio que lance.
        var circuito = Nacer(Principal(UsuarioA));
        var liberacion = new LiberacionDelCupoAlCerrarCircuito(circuito.ServiceProvider.GetRequiredService<AdmisionDelCircuito>());

        await liberacion.OnCircuitClosedAsync(null!, CancellationToken.None);
        _registro.Abiertos(Clave(UsuarioA)).Should().Be(0);

        Nacer(Principal(UsuarioA));
        circuito.Dispose();
        _registro.Abiertos(Clave(UsuarioA)).Should().Be(1, "el desechado posterior no libera otra vez");
    }

    [Fact]
    public void Desechar_un_circuito_rechazado_no_libera_el_hueco_de_otro()
    {
        Nacer(Principal(UsuarioA));
        Nacer(Principal(UsuarioA));
        var rechazado = NuevoCircuito();
        Instalar(rechazado, Principal(UsuarioA)).Invoking(a => a()).Should().Throw<LimiteCircuitosExcedidoException>();

        rechazado.Dispose();

        _registro.Abiertos(Clave(UsuarioA)).Should().Be(2);
    }

    [Fact]
    public void El_tope_de_un_usuario_no_afecta_a_otro()
    {
        Nacer(Principal(UsuarioA));
        Nacer(Principal(UsuarioA));

        Nacer(Principal(UsuarioB));

        _registro.Abiertos(Clave(UsuarioB)).Should().Be(1);
    }

    [Fact]
    public void El_tope_cuenta_por_el_Actor_real_aunque_opere_otro_Tenant_o_por_delegacion()
    {
        // Mismo Actor real con dos coordenadas de contexto distintas: un Tenant propio y un Workspace operativo
        // derivado con rol de cartera. Ninguna es autoridad para abrir un cupo nuevo.
        Nacer(Principal(UsuarioA, new Claim(TenantClaimsPrincipalFactory.TipoClaimTenantId, Guid.NewGuid().ToString())));
        Nacer(Principal(UsuarioA,
            new Claim(TenantClaimsPrincipalFactory.TipoClaimTenantId, Guid.NewGuid().ToString()),
            new Claim(RolEfectivoDelWorkspaceMiddleware.TipoClaimRolDeSesionOrigen, "Administrador")));

        var tercero = () => Nacer(Principal(UsuarioA, new Claim(ClaimTypes.Role, "GestorCae")));

        tercero.Should().Throw<LimiteCircuitosExcedidoException>();
    }

    [Fact]
    public void El_prerenderizado_SSR_instala_el_principal_en_el_scope_de_la_peticion_y_no_cuenta()
    {
        Nacer(Principal(UsuarioA));
        Nacer(Principal(UsuarioA));
        var peticion = NuevoCircuito();

        ConHttpContext(peticion.ServiceProvider, Instalar(peticion, Principal(UsuarioA)));

        _registro.Abiertos(Clave(UsuarioA)).Should().Be(Tope, "una carga de página con el tope lleno no se rechaza");
    }

    [Fact]
    public void Un_circuito_con_el_HttpContext_de_la_peticion_de_blazor_si_cuenta()
    {
        // Dentro del circuito el HttpContext sigue siendo el de la petición que lo abrió (ver ISesionDeCircuitoInvalidable),
        // pero su RequestServices es el scope de esa petición, no el del circuito.
        using var peticionBlazor = _raiz.CreateScope();

        ConHttpContext(peticionBlazor.ServiceProvider, () => Nacer(Principal(UsuarioA)));

        _registro.Abiertos(Clave(UsuarioA)).Should().Be(1);
    }

    [Fact]
    public void Un_circuito_sin_sesion_no_cuenta_contra_ningun_usuario()
    {
        for (var i = 0; i < 5; i++)
            Nacer(new ClaimsPrincipal(new ClaimsIdentity()));

        RegistroCircuitosPorUsuario.ClaveDelActorReal(new ClaimsPrincipal(new ClaimsIdentity())).Should().BeNull();
    }

    [Fact]
    public void Admisiones_simultaneas_del_mismo_usuario_no_pasan_del_tope()
    {
        // Sin el cerrojo de TryAdmitir, varias lecturas del mismo recuento antes de escribirlo admiten de más o pierden
        // cuentas (o rompen el diccionario). Hilos dedicados y una barrera para que lleguen a la vez.
        const int hilos = 16;
        const int tope = 3;
        for (var ronda = 0; ronda < 300; ronda++)
        {
            var registro = new RegistroCircuitosPorUsuario();
            var admitidos = 0;
            Exception? fallo = null;
            using var barrera = new Barrier(hilos);
            var trabajadores = Enumerable.Range(0, hilos).Select(_ => new Thread(() =>
            {
                try
                {
                    barrera.SignalAndWait();
                    if (registro.TryAdmitir("actor", tope, out _))
                        Interlocked.Increment(ref admitidos);
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref fallo, ex, null);
                }
            })).ToList();

            trabajadores.ForEach(t => t.Start());
            trabajadores.ForEach(t => t.Join());

            fallo.Should().BeNull($"ronda {ronda}");
            admitidos.Should().Be(tope, $"ronda {ronda}: con {hilos} a la vez se admiten exactamente {tope}");
            registro.Abiertos("actor").Should().Be(tope, $"ronda {ronda}: ninguna admisión se pierde");
        }
    }

    [Fact]
    public void Las_opciones_por_defecto_son_validas_y_rechazan_menos_conexiones_que_circuitos()
    {
        new OpcionesLimiteCircuitos().SonValidas().Should().BeTrue();
        new OpcionesLimiteCircuitos { CircuitosPorUsuario = 10, ConexionesSimultaneas = 9 }.SonValidas().Should().BeFalse();
        new OpcionesLimiteCircuitos { CircuitosPorUsuario = 0 }.SonValidas().Should().BeFalse();
        new OpcionesLimiteCircuitos { NegociacionesPorMinuto = 0 }.SonValidas().Should().BeFalse();
    }

    public void Dispose()
    {
        foreach (var circuito in _circuitos)
            circuito.Dispose();
        _raiz.Dispose();
    }

    private IServiceScope NuevoCircuito()
    {
        var circuito = _raiz.CreateScope();
        _circuitos.Add(circuito);
        return circuito;
    }

    private IServiceScope Nacer(ClaimsPrincipal principal)
    {
        var circuito = NuevoCircuito();
        Instalar(circuito, principal)();
        return circuito;
    }

    /// <summary>El accesor guarda el contexto en un AsyncLocal estático: se limpia para no contaminar otros tests.</summary>
    private void ConHttpContext(IServiceProvider servicios, Action accion)
    {
        var accesor = _raiz.GetRequiredService<IHttpContextAccessor>();
        accesor.HttpContext = new DefaultHttpContext { RequestServices = servicios };
        try
        {
            accion();
        }
        finally
        {
            accesor.HttpContext = null;
        }
    }

    /// <summary>Lo que hace <c>CircuitHost.SetCircuitUser</c>.</summary>
    private static Action Instalar(IServiceScope circuito, ClaimsPrincipal principal) => () =>
        ((IHostEnvironmentAuthenticationStateProvider)circuito.ServiceProvider.GetRequiredService<AuthenticationStateProvider>())
            .SetAuthenticationState(Task.FromResult(new AuthenticationState(principal)));

    private static string Clave(Guid usuario) => usuario.ToString("N");

    private static ClaimsPrincipal Principal(Guid usuario, params Claim[] otros) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, usuario.ToString()), .. otros], "Identity.Application"));
}
