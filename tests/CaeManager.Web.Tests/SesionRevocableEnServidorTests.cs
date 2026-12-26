using System.Security.Claims;
using System.Text.Encodings.Web;
using CaeManager.Application.Tenants;
using CaeManager.Infrastructure.Autenticacion;
using CaeManager.Infrastructure.Seguridad;
using CaeManager.Domain.Seguridad;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using CaeManager.Application.Common;
using CaeManager.Application.Plataforma.Commands.CerrarSesionPrivilegiada;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.Account;
using CaeManager.Web.Services;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Opciones = Microsoft.Extensions.Options.Options;

namespace CaeManager.Web.Tests;

/// <summary>
/// Revocación de sesión en servidor: el identificador de sesión se emite y se registra en cada
/// inicio de sesión (<see cref="SignInManagerCuentaDesactivada.SignInWithClaimsAsync"/>), se conserva
/// al refrescar la cookie, la revalidación rechaza la cookie sin él o con su sesión revocada, y cerrar
/// sesión revoca solo esa sesión (<see cref="CierreSesionEnServidor"/>), cierra la Sesión Privilegiada
/// seleccionada y, en «todos los dispositivos», cierra todas.
/// </summary>
public class SesionRevocableEnServidorTests
{
    private static readonly Guid TenantPropietario = Guid.NewGuid();

    [Fact]
    public async Task El_token_de_extension_deja_de_autenticar_al_revocar_su_sesion()
    {
        var estado = new EstadoOperativoFalso();
        var (gestor, _, sesiones, cuenta) = Montar(estadoOperativo: estado);
        var protector = new EphemeralDataProtectionProvider();
        var sid = Guid.NewGuid();
        var token = TokenSesionExtension.Proteger(protector, cuenta.Id, cuenta.SecurityStamp!, sid, MarcasSesionDePrueba.Recientes(), 0);
        async Task<AuthenticateResult> Autenticar(string valor)
        {
            var handler = new ExtensionAuthenticationHandler(
                new MonitorExtension(), NullLoggerFactory.Instance, UrlEncoder.Default, protector,
                gestor.UserManager, new UserClaimsPrincipalFactory<ApplicationUser>(gestor.UserManager, Opciones.Create(new IdentityOptions())), sesiones, estado,
                new SesionOrigenExtension(new ActividadSesiones(), TimeProvider.System), new GeneracionPoliticaExtensionFalsa());
            var http = new DefaultHttpContext();
            http.Request.Headers.Authorization = $"Extension {valor}";
            await handler.InitializeAsync(new AuthenticationScheme("Extension", null, typeof(ExtensionAuthenticationHandler)), http);
            return await handler.AuthenticateAsync();
        }

        (await Autenticar(token)).Succeeded.Should().BeTrue();
        sesiones.ConsultasPorCuenta.Should().Contain((cuenta.Id, sid));
        estado.Suspendido = cuenta.TenantId;
        (await Autenticar(token)).Succeeded.Should().BeFalse("la suspensión del Tenant corta la extensión al instante");
        estado.Suspendido = Guid.NewGuid();
        (await Autenticar(token)).Succeeded.Should().BeTrue("la suspensión de otro Tenant no corta esta cuenta");
        estado.Suspendido = null;
        await sesiones.RevocarAsync(cuenta.Id, sid);
        (await Autenticar(token)).Succeeded.Should().BeFalse();
        var otroToken = TokenSesionExtension.Proteger(protector, cuenta.Id, cuenta.SecurityStamp!, Guid.NewGuid(), MarcasSesionDePrueba.Recientes(), 0);
        (await Autenticar(otroToken)).Succeeded.Should().BeTrue();
        cuenta.SecurityStamp = "sello-rotado";
        (await Autenticar(otroToken)).Succeeded.Should().BeFalse();
    }

    /// <summary>
    /// Issue #1891 (ASVS 4.0.3 V3.3.2): el token deja de autenticar cuando su sesión de origen vence por inactividad,
    /// con el plazo que trae el principal construido para la cuenta del token, y usarlo no renueva esa sesión. Solo una
    /// interacción de la interfaz web, anotada en <see cref="ActividadSesiones"/>, la mantiene viva.
    /// </summary>
    [Fact]
    public async Task El_token_de_extension_deja_de_autenticar_al_vencer_su_sesion_de_origen_por_inactividad()
    {
        var (gestor, _, sesiones, cuenta) = Montar();
        var protector = new EphemeralDataProtectionProvider();
        var actividad = new ActividadSesiones();
        var reloj = new RelojFijo(DateTimeOffset.UtcNow);
        var sid = Guid.NewGuid();
        var emision = reloj.Ahora;
        var token = TokenSesionExtension.Proteger(protector, cuenta.Id, cuenta.SecurityStamp!, sid, new MarcasSesionOrigen(emision.AddMinutes(-1), emision, TimeSpan.FromMinutes(5)), 0);
        var fabrica = new FabricaConPlazo(gestor.UserManager, minutos: 5);
        async Task<AuthenticateResult> Autenticar()
        {
            var handler = new ExtensionAuthenticationHandler(
                new MonitorExtension(), NullLoggerFactory.Instance, UrlEncoder.Default, protector,
                gestor.UserManager, fabrica, sesiones, new EstadoOperativoFalso(), new SesionOrigenExtension(actividad, reloj), new GeneracionPoliticaExtensionFalsa());
            var http = new DefaultHttpContext();
            http.Request.Headers.Authorization = $"Extension {token}";
            await handler.InitializeAsync(new AuthenticationScheme("Extension", null, typeof(ExtensionAuthenticationHandler)), http);
            return await handler.AuthenticateAsync();
        }

        reloj.Ahora = emision.AddMinutes(4);
        (await Autenticar()).Succeeded.Should().BeTrue("dentro del plazo de 5 minutos del Tenant propietario");
        actividad.Leer(sid).Should().BeNull("usar la extensión no es una interacción de la sesión de origen");

        reloj.Ahora = emision.AddMinutes(5);
        var vencido = await Autenticar();
        vencido.Succeeded.Should().BeFalse("cinco minutos sin interacción vencen la sesión de origen y con ella el token");
        vencido.Failure!.Message.Should().Be("Token inválido o caducado.");

        fabrica.Minutos = 30;
        (await Autenticar()).Succeeded.Should().BeFalse("ampliar el plazo del Tenant no revive un token cuya sesión de origen ya venció");
        fabrica.Minutos = 5;

        actividad.Anotar(sid, emision.AddMinutes(3));
        (await Autenticar()).Succeeded.Should().BeTrue("una interacción de la interfaz web dentro del plazo mantiene viva la sesión");
        actividad.Anotar(Guid.NewGuid(), reloj.Ahora);
        reloj.Ahora = emision.AddMinutes(8);
        (await Autenticar()).Succeeded.Should().BeFalse("la interacción de otra sesión no cuenta");

        var emitidoCon30 = TokenSesionExtension.Proteger(protector, cuenta.Id, cuenta.SecurityStamp!, sid, new MarcasSesionOrigen(reloj.Ahora.AddMinutes(-6), reloj.Ahora.AddMinutes(-6), TimeSpan.FromMinutes(30)), 0);
        token = emitidoCon30;
        (await Autenticar()).Succeeded.Should().BeFalse("acortar el plazo del Tenant rige ya para el token emitido con uno más largo");
        fabrica.Minutos = 30;
        (await Autenticar()).Succeeded.Should().BeTrue("el plazo es el del principal de la cuenta, leído en cada petición, hasta el que regía al emitir");
    }

    /// <summary>Issue #1891: el tope desde el inicio de la sesión de origen corta el token aunque haya interacción reciente.</summary>
    [Fact]
    public async Task El_token_de_extension_no_sobrevive_al_tope_de_su_sesion_de_origen()
    {
        var (gestor, _, sesiones, cuenta) = Montar();
        var protector = new EphemeralDataProtectionProvider();
        var reloj = new RelojFijo(DateTimeOffset.UtcNow);
        var sid = Guid.NewGuid();
        var actividad = new ActividadSesiones();
        var inicio = reloj.Ahora.AddHours(-12).AddMinutes(1);
        var token = TokenSesionExtension.Proteger(protector, cuenta.Id, cuenta.SecurityStamp!, sid, new MarcasSesionOrigen(inicio, reloj.Ahora, TimeSpan.FromMinutes(30)), 0);
        async Task<AuthenticateResult> Autenticar()
        {
            var handler = new ExtensionAuthenticationHandler(
                new MonitorExtension(), NullLoggerFactory.Instance, UrlEncoder.Default, protector,
                gestor.UserManager, new FabricaConPlazo(gestor.UserManager, minutos: 30), sesiones, new EstadoOperativoFalso(),
                new SesionOrigenExtension(actividad, reloj), new GeneracionPoliticaExtensionFalsa());
            var http = new DefaultHttpContext();
            http.Request.Headers.Authorization = $"Extension {token}";
            await handler.InitializeAsync(new AuthenticationScheme("Extension", null, typeof(ExtensionAuthenticationHandler)), http);
            return await handler.AuthenticateAsync();
        }

        (await Autenticar()).Succeeded.Should().BeTrue();
        reloj.Ahora = reloj.Ahora.AddMinutes(1);
        actividad.Anotar(sid, reloj.Ahora);
        (await Autenticar()).Succeeded.Should().BeFalse("doce horas desde el inicio de la sesión de origen");
    }

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public DateTimeOffset Ahora { get; set; } = ahora;
        public override DateTimeOffset GetUtcNow() => Ahora;
    }

    /// <summary>La fábrica de Identity más el plazo de inactividad del Tenant propietario, como hace <see cref="TenantClaimsPrincipalFactory"/>.</summary>
    private sealed class FabricaConPlazo(UserManager<ApplicationUser> userManager, int minutos)
        : UserClaimsPrincipalFactory<ApplicationUser>(userManager, Opciones.Create(new IdentityOptions()))
    {
        public int Minutos { get; set; } = minutos;

        public override async Task<ClaimsPrincipal> CreateAsync(ApplicationUser user)
        {
            var principal = await base.CreateAsync(user);
            ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim(
                TenantClaimsPrincipalFactory.TipoClaimMinutosInactividad, Minutos.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            return principal;
        }
    }

    /// <summary>
    /// #2294 (decisión del 2026-11-16): el token emitido en la generación N de la política del Tenant propietario de
    /// la cuenta deja de autenticar al subirla a N+1 y no vuelve a valer; el emitido en N+1 sí vale. La generación que
    /// se consulta es siempre la del Tenant propietario de la cuenta, y subir la de otro Tenant no afecta. Si no se
    /// puede leer, se rechaza.
    /// </summary>
    [Fact]
    public async Task El_token_de_extension_vence_para_siempre_al_subir_la_generacion_de_la_politica()
    {
        var (gestor, _, sesiones, cuenta) = Montar();
        var protector = new EphemeralDataProtectionProvider();
        var generaciones = new GeneracionPoliticaExtensionFalsa();
        var sid = Guid.NewGuid();
        var deN = TokenSesionExtension.Proteger(protector, cuenta.Id, cuenta.SecurityStamp!, sid, MarcasSesionDePrueba.Recientes(), 0);
        async Task<AuthenticateResult> Autenticar(string valor)
        {
            var handler = new ExtensionAuthenticationHandler(
                new MonitorExtension(), NullLoggerFactory.Instance, UrlEncoder.Default, protector,
                gestor.UserManager, new UserClaimsPrincipalFactory<ApplicationUser>(gestor.UserManager, Opciones.Create(new IdentityOptions())), sesiones,
                new EstadoOperativoFalso(), new SesionOrigenExtension(new ActividadSesiones(), TimeProvider.System), generaciones);
            var http = new DefaultHttpContext();
            http.Request.Headers.Authorization = $"Extension {valor}";
            await handler.InitializeAsync(new AuthenticationScheme("Extension", null, typeof(ExtensionAuthenticationHandler)), http);
            return await handler.AuthenticateAsync();
        }

        (await Autenticar(deN)).Succeeded.Should().BeTrue("la generación del token es la vigente");

        generaciones.Subir(Guid.NewGuid());
        (await Autenticar(deN)).Succeeded.Should().BeTrue("subir la generación de otro Tenant no afecta a esta cuenta");
        generaciones.Consultados.Should().OnlyContain(t => t == cuenta.TenantId, "solo cuenta la del Tenant propietario de la cuenta");

        generaciones.Subir(cuenta.TenantId);
        var vencido = await Autenticar(deN);
        vencido.Succeeded.Should().BeFalse("el token es de una generación anterior a la vigente");
        vencido.Failure!.Message.Should().Be("Token inválido o caducado.");

        var deN1 = TokenSesionExtension.Proteger(protector, cuenta.Id, cuenta.SecurityStamp!, sid, MarcasSesionDePrueba.Recientes(), 1);
        (await Autenticar(deN1)).Succeeded.Should().BeTrue("el token de la generación nueva vale");
        (await Autenticar(deN)).Succeeded.Should().BeFalse("el de la anterior no revive aunque se emita otro");

        var deFuturo = TokenSesionExtension.Proteger(protector, cuenta.Id, cuenta.SecurityStamp!, sid, MarcasSesionDePrueba.Recientes(), 2);
        (await Autenticar(deFuturo)).Succeeded.Should().BeFalse("una generación que el Tenant aún no tiene no se admite");

        generaciones.HacerIlegible(cuenta.TenantId);
        (await Autenticar(deN1)).Succeeded.Should().BeFalse("sin poder leer la generación, fallo cerrado");
        generaciones.HacerLegible(cuenta.TenantId);
        (await Autenticar(deN1)).Succeeded.Should().BeTrue("discrimina: el rechazo anterior era por la lectura");
    }

    /// <summary>#2294: la emisión lleva la generación vigente del Tenant propietario de la cuenta, y sin poder leerla no emite.</summary>
    [Fact]
    public async Task Emision_lleva_la_generacion_vigente_del_Tenant_propietario_y_no_emite_sin_ella()
    {
        var sellos = new SellosFalsos();
        var (gestor, _, sesiones, cuenta) = Montar(sellos: sellos);
        var protector = new EphemeralDataProtectionProvider();
        var generaciones = new GeneracionPoliticaExtensionFalsa();
        generaciones.Subir(cuenta.TenantId);
        generaciones.Subir(cuenta.TenantId);
        generaciones.Subir(Guid.NewGuid());
        var sid = Guid.NewGuid();

        var emitido = await EmisorTokenExtension.EmitirAsync(cuenta.Id, sid, cuenta.SecurityStamp, gestor.UserManager, protector, sesiones, sellos, new SeleccionFalsa(null), NullLoggerFactory.Instance, MarcasSesionDePrueba.Recientes(), generaciones);
        emitido.EsExitoso.Should().BeTrue();
        TokenSesionExtension.Leer(protector, emitido.Valor.Token)!.GeneracionPolitica.Should().Be(2);
        generaciones.Consultados.Should().Equal(cuenta.TenantId);

        generaciones.HacerIlegible(cuenta.TenantId);
        var sinGeneracion = await EmisorTokenExtension.EmitirAsync(cuenta.Id, sid, cuenta.SecurityStamp, gestor.UserManager, protector, sesiones, sellos, new SeleccionFalsa(null), NullLoggerFactory.Instance, MarcasSesionDePrueba.Recientes(), generaciones);
        sinGeneracion.EsFallido.Should().BeTrue();
        sinGeneracion.Error!.Codigo.Should().Be("Extension.SesionNoVigente");
    }

    /// <summary>
    /// #2294: el plazo de las marcas sale del principal del circuito, que puede ser anterior a un acortamiento. El token
    /// sale con el menor entre ese plazo y el de la base, leído en la misma fila que la generación; si no, un token de la
    /// generación nueva llevaría el plazo largo y volvería a valer al ampliarlo. Ampliar en la base no alarga el del
    /// principal, y una sesión que ya venció con el plazo de la base no emite.
    /// </summary>
    [Fact]
    public async Task Emision_no_lleva_un_plazo_mas_largo_que_el_vigente_en_la_base()
    {
        var sellos = new SellosFalsos();
        var (gestor, _, sesiones, cuenta) = Montar(sellos: sellos);
        var protector = new EphemeralDataProtectionProvider();
        var generaciones = new GeneracionPoliticaExtensionFalsa();
        var sid = Guid.NewGuid();
        var ahora = DateTimeOffset.UtcNow;
        var conPlazoDelPrincipal = new MarcasSesionOrigen(ahora.AddMinutes(-3), ahora.AddMinutes(-1), TimeSpan.FromMinutes(30));

        // Acortado a 10 en la base; el principal del circuito aún dice 30.
        generaciones.Subir(cuenta.TenantId);
        generaciones.FijarMinutos(cuenta.TenantId, 10);
        var acortado = await EmisorTokenExtension.EmitirAsync(cuenta.Id, sid, cuenta.SecurityStamp, gestor.UserManager, protector, sesiones, sellos, new SeleccionFalsa(null), NullLoggerFactory.Instance, conPlazoDelPrincipal, generaciones);
        acortado.EsExitoso.Should().BeTrue();
        var carga = TokenSesionExtension.Leer(protector, acortado.Valor.Token)!;
        carga.Marcas.PlazoInactividad.Should().Be(TimeSpan.FromMinutes(10), "rige el plazo de la base, no el del principal");
        carga.GeneracionPolitica.Should().Be(1);

        // Ampliado a 60 en la base: el del principal, 30, sigue siendo el menor.
        generaciones.FijarMinutos(cuenta.TenantId, 60);
        var ampliado = await EmisorTokenExtension.EmitirAsync(cuenta.Id, sid, cuenta.SecurityStamp, gestor.UserManager, protector, sesiones, sellos, new SeleccionFalsa(null), NullLoggerFactory.Instance, conPlazoDelPrincipal, generaciones);
        TokenSesionExtension.Leer(protector, ampliado.Valor.Token)!.Marcas.PlazoInactividad.Should().Be(TimeSpan.FromMinutes(30));

        // Última interacción hace 15 minutos: vigente con 30, vencida con los 10 de la base.
        generaciones.FijarMinutos(cuenta.TenantId, 10);
        var vencida = await EmisorTokenExtension.EmitirAsync(cuenta.Id, sid, cuenta.SecurityStamp, gestor.UserManager, protector, sesiones, sellos, new SeleccionFalsa(null), NullLoggerFactory.Instance,
            conPlazoDelPrincipal with { UltimaInteraccion = ahora.AddMinutes(-15) }, generaciones);
        vencida.EsFallido.Should().BeTrue();
        vencida.Error!.Codigo.Should().Be("Extension.SesionNoVigente");
    }

    [Fact]
    public async Task Emision_rechaza_sesion_ausente_o_revocada()
    {
        var sellos = new SellosFalsos();
        var (gestor, _, sesiones, cuenta) = Montar(sellos: sellos);
        var protector = new EphemeralDataProtectionProvider();
        var sid = Guid.NewGuid();
        (await EmisorTokenExtension.EmitirAsync(cuenta.Id, null, cuenta.SecurityStamp, gestor.UserManager, protector, sesiones, sellos, new SeleccionFalsa(null), NullLoggerFactory.Instance, MarcasSesionDePrueba.Recientes(), new GeneracionPoliticaExtensionFalsa())).EsFallido.Should().BeTrue();
        // Issue #1891: sin marcas, la sesión de origen ya venció por su tope o por inactividad.
        var sinMarcas = await EmisorTokenExtension.EmitirAsync(cuenta.Id, sid, cuenta.SecurityStamp, gestor.UserManager, protector, sesiones, sellos, new SeleccionFalsa(null), NullLoggerFactory.Instance, null, new GeneracionPoliticaExtensionFalsa());
        sinMarcas.EsFallido.Should().BeTrue();
        sinMarcas.Error!.Codigo.Should().Be("Extension.SesionNoVigente");
        var marcas = new MarcasSesionOrigen(DateTimeOffset.UtcNow.AddMinutes(-7), DateTimeOffset.UtcNow.AddMinutes(-2), TimeSpan.FromMinutes(30));
        var emitido = await EmisorTokenExtension.EmitirAsync(cuenta.Id, sid, cuenta.SecurityStamp, gestor.UserManager, protector, sesiones, sellos, new SeleccionFalsa(null), NullLoggerFactory.Instance, marcas, new GeneracionPoliticaExtensionFalsa());
        emitido.EsExitoso.Should().BeTrue();
        TokenSesionExtension.Leer(protector, emitido.Valor.Token)!.Marcas.Should().Be(
            new MarcasSesionOrigen(
                DateTimeOffset.FromUnixTimeSeconds(marcas.Inicio.ToUnixTimeSeconds()),
                DateTimeOffset.FromUnixTimeSeconds(marcas.UltimaInteraccion.ToUnixTimeSeconds()),
                TimeSpan.FromMinutes(30)),
            "el token lleva las marcas de la sesión de origen que se le pasan, al segundo");
        await sesiones.RevocarAsync(cuenta.Id, sid);
        (await EmisorTokenExtension.EmitirAsync(cuenta.Id, sid, cuenta.SecurityStamp, gestor.UserManager, protector, sesiones, sellos, new SeleccionFalsa(null), NullLoggerFactory.Instance, MarcasSesionDePrueba.Recientes(), new GeneracionPoliticaExtensionFalsa())).EsFallido.Should().BeTrue();
    }

    [Theory]
    [InlineData("sello-obsoleto")]
    [InlineData(null)]
    public async Task Emision_rechaza_la_sesion_con_sello_obsoleto_aunque_su_fila_siga_viva(string? selloDeLaCookie)
    {
        var sellos = new SellosFalsos();
        var (gestor, _, sesiones, cuenta) = Montar(sellos: sellos);
        var protector = new EphemeralDataProtectionProvider();

        var resultado = await EmisorTokenExtension.EmitirAsync(cuenta.Id, Guid.NewGuid(), selloDeLaCookie, gestor.UserManager, protector, sesiones, sellos, new SeleccionFalsa(null), NullLoggerFactory.Instance, MarcasSesionDePrueba.Recientes(), new GeneracionPoliticaExtensionFalsa());

        resultado.EsFallido.Should().BeTrue("el token saldría con el sello nuevo para una sesión que no lo ha visto");
        resultado.Error.Codigo.Should().Be("Extension.SesionNoVigente");
    }

    /// <summary>
    /// En el circuito de «Conectar extensión» la entidad puede seguir rastreada desde antes del cambio de
    /// credencial: coincide con la cookie y ninguna de las dos es ya el sello de la cuenta.
    /// </summary>
    [Fact]
    public async Task Emision_compara_con_la_lectura_vigente_y_no_con_la_entidad_rastreada()
    {
        var sellos = new SellosFalsos();
        var (gestor, _, sesiones, cuenta) = Montar(sellos: sellos);
        var selloEnLaCookie = cuenta.SecurityStamp;
        sellos.EnBase = "sello-del-restablecimiento";

        var resultado = await EmisorTokenExtension.EmitirAsync(cuenta.Id, Guid.NewGuid(), selloEnLaCookie, gestor.UserManager, new EphemeralDataProtectionProvider(), sesiones, sellos, new SeleccionFalsa(null), NullLoggerFactory.Instance, MarcasSesionDePrueba.Recientes(), new GeneracionPoliticaExtensionFalsa());

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Extension.SesionNoVigente");
    }

    /// <summary>A la inversa: la cookie lleva el sello vigente y la entidad se quedó atrás. El token lleva el de la cookie.</summary>
    [Fact]
    public async Task Emision_firma_el_token_con_el_sello_verificado_y_no_con_el_de_la_entidad()
    {
        var sellos = new SellosFalsos();
        var (gestor, _, sesiones, cuenta) = Montar(sellos: sellos);
        var protector = new EphemeralDataProtectionProvider();
        const string selloVigente = "sello-del-restablecimiento";
        sellos.EnBase = selloVigente;

        var resultado = await EmisorTokenExtension.EmitirAsync(cuenta.Id, Guid.NewGuid(), selloVigente, gestor.UserManager, protector, sesiones, sellos, new SeleccionFalsa(null), NullLoggerFactory.Instance, MarcasSesionDePrueba.Recientes(), new GeneracionPoliticaExtensionFalsa());

        resultado.EsExitoso.Should().BeTrue();
        TokenSesionExtension.Leer(protector, resultado.Valor.Token)!.SecurityStamp.Should().Be(selloVigente);
    }

    [Fact]
    public async Task Inicio_de_sesion_de_cuenta_inexistente_verifica_hash_ficticio_y_falla()
    {
        var hasher = new HasherEspia();
        var (gestor, _, _, _) = Montar(hasher: hasher, vigilancia: new VigilanciaFalsa());
        var resultado = await gestor.PasswordSignInAsync("ausente@example.test", "clave-introducida", true, true);
        resultado.Succeeded.Should().BeFalse();
        hasher.ContrasenasVerificadas.Should().Equal("clave-introducida");
        hasher.HashVerificado.Should().Be("hash-configurado");
    }

    [Fact]
    public async Task Inicio_de_sesion_de_cuenta_bloqueada_verifica_hash_ficticio_y_sigue_bloqueada()
    {
        var hasher = new HasherEspia();
        var (gestor, _, _, cuenta) = Montar(hasher: hasher, vigilancia: new VigilanciaFalsa());
        cuenta.LockoutEnabled = true;
        cuenta.LockoutEnd = DateTimeOffset.UtcNow.AddMinutes(15);
        cuenta.PasswordHash = "hash-real";

        var resultado = await gestor.PasswordSignInAsync(cuenta.UserName!, "clave-introducida", true, true);

        resultado.IsLockedOut.Should().BeTrue();
        hasher.ContrasenasVerificadas.Should().Equal("clave-introducida");
        hasher.HashVerificado.Should().Be("hash-configurado", "la cuenta bloqueada no compara su hash real, solo el ficticio");
    }

    [Fact]
    public async Task Inicio_de_sesion_de_cuenta_sin_contrasena_local_verifica_hash_ficticio()
    {
        var hasher = new HasherEspia();
        var (gestor, _, _, cuenta) = Montar(hasher: hasher, vigilancia: new VigilanciaFalsa());
        cuenta.PasswordHash = null;

        var resultado = await gestor.PasswordSignInAsync(cuenta.UserName!, "clave-introducida", true, false);

        resultado.Succeeded.Should().BeFalse();
        hasher.ContrasenasVerificadas.Should().Equal("clave-introducida");
        hasher.HashVerificado.Should().Be("hash-configurado");
    }

    [Fact]
    public async Task Contrasena_erronea_de_cuenta_normal_verifica_una_sola_vez_su_hash_real()
    {
        var hasher = new HasherEspia();
        var (gestor, _, _, cuenta) = Montar(hasher: hasher, vigilancia: new VigilanciaFalsa());
        cuenta.PasswordHash = "hash-real";

        var resultado = await gestor.PasswordSignInAsync(cuenta.UserName!, "clave-introducida", true, false);

        resultado.Succeeded.Should().BeFalse();
        hasher.ContrasenasVerificadas.Should().Equal(["clave-introducida"], "sin el ficticio de más: el coste no se duplica");
        hasher.HashVerificado.Should().Be("hash-real");
    }

    private sealed class HasherEspia : IPasswordHasher<ApplicationUser>
    {
        public List<string> ContrasenasVerificadas { get; } = [];
        public string? HashVerificado { get; private set; }
        public string HashPassword(ApplicationUser user, string password) => "hash-configurado";
        public PasswordVerificationResult VerifyHashedPassword(ApplicationUser user, string hashedPassword, string providedPassword)
        {
            HashVerificado = hashedPassword;
            ContrasenasVerificadas.Add(providedPassword);
            return PasswordVerificationResult.Failed;
        }
    }

    private sealed class VigilanciaFalsa : IVigilanciaInicioSesion
    {
        public Task<bool> PermiteOrigenAsync(Guid usuarioId, Guid tenantId, CancellationToken ct = default) => Task.FromResult(true);
        public Task RegistrarAsync(Guid? usuarioId, Guid? tenantId, MetodoInicioSesion metodo, ResultadoInicioSesion resultado,
            SenalesInicioSesion senalesConocidas = SenalesInicioSesion.Ninguna, CancellationToken ct = default) => Task.CompletedTask;
        public Task<ResultadoNoHeSidoYo> ConfirmarNoHeSidoYoAsync(string usuarioId, string codigo, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class MonitorExtension : IOptionsMonitor<ExtensionAuthenticationSchemeOptions>
    {
        public ExtensionAuthenticationSchemeOptions CurrentValue { get; } = new();
        public ExtensionAuthenticationSchemeOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<ExtensionAuthenticationSchemeOptions, string?> listener) => null;
    }


    [Fact]
    public async Task Iniciar_sesion_registra_un_sid_en_el_Tenant_propietario_y_lo_pone_en_la_cookie()
    {
        var (gestor, autenticacion, sesiones, cuenta) = Montar();

        await gestor.SignInAsync(cuenta, isPersistent: false);

        sesiones.Registradas.Should().ContainSingle();
        var (usuario, tenant, sid) = sesiones.Registradas[0];
        usuario.Should().Be(cuenta.Id);
        tenant.Should().Be(TenantPropietario);
        SignInManagerCuentaDesactivada.LeerSid(autenticacion.Emitido).Should().Be(sid);
    }

    [Fact]
    public async Task Dos_inicios_de_sesion_son_dos_sesiones_distintas()
    {
        var (gestor, _, sesiones, cuenta) = Montar();

        await gestor.SignInAsync(cuenta, isPersistent: false);
        await gestor.SignInAsync(cuenta, isPersistent: false);

        sesiones.Registradas.Select(r => r.Sid).Distinct().Should().HaveCount(2);
    }

    [Fact]
    public async Task Descarta_el_sid_que_llegue_entre_los_claims_adicionales()
    {
        var (gestor, autenticacion, sesiones, cuenta) = Montar();
        var impuesto = Guid.NewGuid();

        await gestor.SignInWithClaimsAsync(cuenta, null, [new Claim(SignInManagerCuentaDesactivada.ClaimSid, impuesto.ToString("N"))]);

        autenticacion.Emitido!.FindAll(SignInManagerCuentaDesactivada.ClaimSid).Should().ContainSingle();
        SignInManagerCuentaDesactivada.LeerSid(autenticacion.Emitido).Should().Be(sesiones.Registradas.Single().Sid).And.NotBe(impuesto);
    }

    [Fact]
    public async Task Refrescar_la_cookie_conserva_su_sid_sin_registrar_otra_sesion()
    {
        var (gestor, autenticacion, sesiones, cuenta) = Montar();
        await gestor.SignInAsync(cuenta, isPersistent: false);
        var original = SignInManagerCuentaDesactivada.LeerSid(autenticacion.Emitido);
        autenticacion.Cookie = autenticacion.Emitido;

        await gestor.RefreshSignInAsync(cuenta);

        sesiones.Registradas.Should().ContainSingle("refrescar no abre una sesión nueva");
        SignInManagerCuentaDesactivada.LeerSid(autenticacion.Emitido).Should().Be(original);
        sesiones.Revocadas.Should().BeEmpty("refrescar no sustituye la sesión: la conserva");
    }

    [Fact]
    public async Task Refrescar_una_sesion_revocada_no_reemite_la_cookie()
    {
        var (gestor, autenticacion, sesiones, cuenta) = Montar();
        await gestor.SignInAsync(cuenta, isPersistent: false);
        var emitida = autenticacion.Emitido;
        autenticacion.Cookie = emitida;
        sesiones.Revocadas.Add(SignInManagerCuentaDesactivada.LeerSid(emitida)!.Value);

        await gestor.RefreshSignInAsync(cuenta);

        autenticacion.Emitido.Should().BeSameAs(emitida, "una cookie nueva aplazaría el rechazo de la sesión revocada");
        sesiones.Registradas.Should().ContainSingle("tampoco abre una sesión nueva en su lugar");
    }

    /// <summary>
    /// C4 H3 y C5 H1 de la auditoría de la PR #1974: una sesión que escapó a la revocación, aún sin
    /// revalidar, activa el TOTP. Esa rotación es suya, pero sobre un sello que su cookie no llevaba.
    /// </summary>
    [Fact]
    public async Task Refrescar_tras_rotar_sobre_un_sello_que_la_cookie_no_llevaba_no_reemite()
    {
        var sellos = new SellosFalsos();
        var (gestor, autenticacion, sesiones, cuenta) = Montar(sellos: sellos);
        await gestor.SignInAsync(cuenta, isPersistent: false);
        var emitida = autenticacion.Emitido;
        autenticacion.Cookie = emitida;
        cuenta.SecurityStamp = sellos.EnBase = "sello-de-otro-cambio-de-credencial";

        await gestor.UserManager.UpdateSecurityStampAsync(cuenta);
        await gestor.RefreshSignInAsync(cuenta);

        autenticacion.Emitido.Should().BeSameAs(emitida, "saldría con el sello nuevo y un IssuedUtc nuevo");
        sesiones.Registradas.Should().ContainSingle("tampoco abre una sesión nueva en su lugar");
    }

    [Fact]
    public async Task Refrescar_tras_el_propio_cambio_de_credencial_conserva_la_sesion_con_el_sello_nuevo()
    {
        var (gestor, autenticacion, _, cuenta) = Montar();
        await gestor.SignInAsync(cuenta, isPersistent: false);
        var original = SignInManagerCuentaDesactivada.LeerSid(autenticacion.Emitido);
        autenticacion.Cookie = autenticacion.Emitido;

        await gestor.UserManager.UpdateSecurityStampAsync(cuenta);
        await gestor.UserManager.UpdateSecurityStampAsync(cuenta);
        await gestor.RefreshSignInAsync(cuenta);

        autenticacion.Emitido.Should().NotBeSameAs(autenticacion.Cookie, "quien cambia su credencial no pierde su sesión");
        autenticacion.Emitido!.FindFirstValue(ClaimSello).Should().Be(cuenta.SecurityStamp);
        SignInManagerCuentaDesactivada.LeerSid(autenticacion.Emitido).Should().Be(original);
    }

    [Fact]
    public async Task Refrescar_sin_rotar_una_cookie_con_el_sello_vigente_la_reemite()
    {
        var (gestor, autenticacion, _, cuenta) = Montar();
        await gestor.SignInAsync(cuenta, isPersistent: false);
        autenticacion.Cookie = autenticacion.Emitido;

        await gestor.RefreshSignInAsync(cuenta);

        autenticacion.Emitido.Should().NotBeSameAs(autenticacion.Cookie);
    }

    /// <summary>
    /// #1831: un refresco no crea la marca de autenticación reciente, tampoco cuando su cookie no lleva un
    /// talveg:sid legible y la emisión se registra como sesión nueva.
    /// </summary>
    [Fact]
    public async Task Refrescar_una_cookie_sin_sid_no_crea_la_marca_de_autenticacion_reciente()
    {
        var (gestor, autenticacion, _, cuenta) = Montar();
        await gestor.SignInAsync(cuenta, isPersistent: false);
        autenticacion.Emitido!.HasClaim(c => c.Type == SignInManagerCuentaDesactivada.ClaimAutenticacionSesion)
            .Should().BeTrue("control: el inicio con contraseña sí la lleva");
        autenticacion.Cookie = new ClaimsPrincipal(new ClaimsIdentity(
            autenticacion.Emitido.Claims.Where(c => c.Type is not SignInManagerCuentaDesactivada.ClaimSid
                and not SignInManagerCuentaDesactivada.ClaimAutenticacionSesion),
            autenticacion.Emitido.Identity!.AuthenticationType));

        await gestor.RefreshSignInAsync(cuenta);

        autenticacion.Emitido.Should().NotBeSameAs(autenticacion.Cookie, "control: se reemite");
        autenticacion.Emitido!.HasClaim(c => c.Type == SignInManagerCuentaDesactivada.ClaimAutenticacionSesion).Should().BeFalse();
    }

    /// <summary>
    /// Revisión Codex de la #33 (MEDIA) y decisión A de 2026-12-01: una cookie de Microsoft que trae la marca de
    /// autenticación reciente vigente (emitida antes del fallo cerrado) no la conserva al refrescarse. Control: la
    /// misma cookie sin rastro de Microsoft sí la conserva.
    /// </summary>
    [Theory]
    [InlineData("contrasena", true)]
    [InlineData("proveedor", false)]
    [InlineData("sso", false)]
    public async Task Refrescar_una_cookie_de_Microsoft_con_la_marca_vigente_no_la_conserva(string metodo, bool conserva)
    {
        var (gestor, autenticacion, _, cuenta) = Montar();
        await gestor.SignInAsync(cuenta, isPersistent: false);
        var marca = autenticacion.Emitido!.FindFirst(SignInManagerCuentaDesactivada.ClaimAutenticacionSesion)?.Value;
        marca.Should().NotBeNull("control: el inicio con contraseña la lleva");
        var claims = autenticacion.Emitido.Claims.ToList();
        if (metodo == "proveedor") claims.Add(new Claim(ClaimTypes.AuthenticationMethod, AzureAdOptions.Esquema));
        if (metodo == "sso") claims.Add(new Claim(RestriccionLoginLocalClaimsTransformation.TipoClaimMetodoLogin,
            RestriccionLoginLocalClaimsTransformation.MetodoLoginSso));
        autenticacion.Cookie = new ClaimsPrincipal(new ClaimsIdentity(claims, autenticacion.Emitido.Identity!.AuthenticationType));

        await gestor.RefreshSignInAsync(cuenta);

        autenticacion.Emitido.Should().NotBeSameAs(autenticacion.Cookie, "control: se reemite");
        autenticacion.Emitido!.FindFirst(SignInManagerCuentaDesactivada.ClaimAutenticacionSesion)?.Value
            .Should().Be(conserva ? marca : null);
    }

    [Fact]
    public async Task Refrescar_con_una_cuenta_cargada_antes_del_cambio_de_credencial_no_reemite()
    {
        var sellos = new SellosFalsos();
        var (gestor, autenticacion, _, cuenta) = Montar(sellos: sellos);
        await gestor.SignInAsync(cuenta, isPersistent: false);
        var emitida = autenticacion.Emitido;
        autenticacion.Cookie = emitida;
        sellos.EnBase = "sello-de-otro-cambio-de-credencial";

        await gestor.RefreshSignInAsync(cuenta);

        autenticacion.Emitido.Should().BeSameAs(emitida, "la cookie y la entidad coinciden entre sí, no con la base");
    }

    [Fact]
    public async Task Refrescar_tras_una_rotacion_que_la_base_no_guardo_no_reemite()
    {
        var sellos = new SellosFalsos();
        var (gestor, autenticacion, _, cuenta) = Montar(sellos: sellos);
        await gestor.SignInAsync(cuenta, isPersistent: false);
        var emitida = autenticacion.Emitido;
        autenticacion.Cookie = emitida;
        var selloDeLaCookie = cuenta.SecurityStamp;

        await gestor.UserManager.UpdateSecurityStampAsync(cuenta);
        sellos.EnBase = selloDeLaCookie;
        await gestor.RefreshSignInAsync(cuenta);

        autenticacion.Emitido.Should().BeSameAs(emitida, "el sello de la entidad no llegó a la base: la concurrencia optimista lo rechazó");
    }

    [Fact]
    public async Task Refrescar_una_cookie_sin_sello_no_reemite()
    {
        var (gestor, autenticacion, _, cuenta) = Montar();
        await gestor.SignInAsync(cuenta, isPersistent: false);
        var emitida = autenticacion.Emitido!;
        var identidad = new ClaimsIdentity(emitida.Claims.Where(c => c.Type != ClaimSello), "test");
        autenticacion.Cookie = new ClaimsPrincipal(identidad);

        await gestor.RefreshSignInAsync(cuenta);

        autenticacion.Emitido.Should().BeSameAs(emitida);
    }

    /// <summary>
    /// La primera rotación de una cuenta sin sello deja nulo el anterior, igual que el de una cookie sin
    /// sello: dos ausencias no son el mismo sello.
    /// </summary>
    [Fact]
    public async Task Una_cookie_sin_sello_no_hereda_la_primera_rotacion_de_una_cuenta_sin_sello()
    {
        var sellos = new SellosFalsos();
        var (gestor, autenticacion, _, cuenta) = Montar(sellos: sellos);
        await gestor.SignInAsync(cuenta, isPersistent: false);
        var emitida = autenticacion.Emitido!;
        autenticacion.Cookie = new ClaimsPrincipal(new ClaimsIdentity(emitida.Claims.Where(c => c.Type != ClaimSello), "test"));
        sellos.AnotarRotacion(cuenta.Id, selloAnterior: null);

        await gestor.RefreshSignInAsync(cuenta);

        autenticacion.Emitido.Should().BeSameAs(emitida);
    }

    [Fact]
    public async Task Refrescar_cuando_la_cuenta_no_se_encuentra_no_reemite()
    {
        var sellos = new SellosFalsos();
        var (gestor, autenticacion, _, cuenta) = Montar(sellos: sellos);
        await gestor.SignInAsync(cuenta, isPersistent: false);
        var emitida = autenticacion.Emitido;
        autenticacion.Cookie = emitida;
        sellos.CuentaAusente = true;

        await gestor.RefreshSignInAsync(cuenta);

        autenticacion.Emitido.Should().BeSameAs(emitida);
    }

    /// <summary>
    /// C4 H3: el inicio verificó la contraseña antigua y se quedó parado mientras un cambio de credencial
    /// terminaba. Se rechaza antes de registrar: quien inicia sesión no tiene aún su contexto firmado, y
    /// la política <c>solo_la_propia_cuenta_revoca</c> le impediría retirar después la fila.
    /// </summary>
    [Fact]
    public async Task Iniciar_sesion_con_un_sello_que_ya_no_es_el_vigente_no_emite_la_cookie_ni_deja_fila()
    {
        var sellos = new SellosFalsos { EnBase = "sello-del-restablecimiento" };
        var (gestor, autenticacion, sesiones, cuenta) = Montar(sellos: sellos);

        await gestor.SignInAsync(cuenta, isPersistent: false);

        autenticacion.Emitido.Should().BeNull();
        sesiones.Registradas.Should().BeEmpty();
        gestor.InicioRechazadoPorSello.Should().BeTrue();
    }

    /// <summary>
    /// El cambio de credencial se cuela entre la primera lectura y el registro: sus revocaciones no vieron la
    /// fila. Por eso se vuelve a leer con la fila ya dentro, y la fila no se queda viva.
    /// </summary>
    [Fact]
    public async Task Si_el_sello_rota_mientras_se_registra_la_sesion_retira_la_fila_y_no_emite_la_cookie()
    {
        var sellos = new SellosFalsos();
        var (gestor, autenticacion, sesiones, cuenta) = Montar(sellos: sellos);
        var registradasAlLeer = new List<int>();
        sellos.AlLeer = () =>
        {
            registradasAlLeer.Add(sesiones.Registradas.Count);
            if (registradasAlLeer.Count == 2) sellos.EnBase = "sello-del-restablecimiento";
        };

        await gestor.SignInAsync(cuenta, isPersistent: false);

        registradasAlLeer.Should().Equal([0, 1], "se lee antes de registrar y otra vez con la fila ya registrada");
        autenticacion.Emitido.Should().BeNull();
        var fila = sesiones.Registradas.Should().ContainSingle().Subject;
        sesiones.RevocadasPorCuenta.Should().Equal([(cuenta.Id, fila.Sid)]);
        gestor.InicioRechazadoPorSello.Should().BeTrue();
    }

    /// <summary>La sesión de la cookie solo se sustituye cuando ya está decidido que habrá una sesión nueva.</summary>
    [Fact]
    public async Task Si_el_sello_rota_mientras_se_registra_la_sesion_no_revoca_la_de_la_cookie_que_iba_a_sustituir()
    {
        var sellos = new SellosFalsos();
        var (gestor, autenticacion, sesiones, cuenta) = Montar(sellos: sellos);
        await gestor.SignInAsync(cuenta, isPersistent: false);
        autenticacion.Cookie = autenticacion.Emitido;
        var sesionDeLaCookie = sesiones.Registradas.Single().Sid;
        var lecturas = 0;
        sellos.AlLeer = () =>
        {
            if (++lecturas == 2) sellos.EnBase = "sello-del-restablecimiento";
        };

        await gestor.SignInAsync(cuenta, isPersistent: false);

        lecturas.Should().Be(2);
        sesiones.Revocadas.Should().NotContain(sesionDeLaCookie);
    }

    [Fact]
    public async Task Un_inicio_que_no_cae_por_el_sello_no_arrastra_el_rechazo_del_anterior()
    {
        var sellos = new SellosFalsos { EnBase = "sello-del-restablecimiento" };
        var (gestor, autenticacion, _, cuenta) = Montar(sellos: sellos);
        await gestor.SignInAsync(cuenta, isPersistent: false);

        sellos.EnBase = cuenta.SecurityStamp;
        await gestor.SignInAsync(cuenta, isPersistent: false);

        gestor.InicioRechazadoPorSello.Should().BeFalse();
        autenticacion.Emitido.Should().NotBeNull();
    }

    /// <summary>
    /// Punto de la revisión: sin cookie, el inicio devolvía Succeeded y constaba como Correcto en
    /// RegistroInicioSesion y como «Login correcto» en el log de la página.
    /// </summary>
    [Fact]
    public async Task Una_contrasena_correcta_con_el_sello_obsoleto_no_es_un_inicio_correcto()
    {
        var vigilancia = new VigilanciaAnotada();
        var sellos = new SellosFalsos { EnBase = "sello-del-restablecimiento" };
        var (gestor, autenticacion, _, cuenta) = Montar(sellos: sellos, vigilancia: vigilancia);
        cuenta.PasswordHash = new PasswordHasher<ApplicationUser>().HashPassword(cuenta, "clave-introducida");

        var resultado = await gestor.PasswordSignInAsync(cuenta, "clave-introducida", isPersistent: false, lockoutOnFailure: false);

        resultado.Succeeded.Should().BeFalse();
        resultado.IsNotAllowed.Should().BeTrue();
        autenticacion.Emitido.Should().BeNull();
        vigilancia.Resultados.Should().NotContain(ResultadoInicioSesion.Correcto).And.Contain(ResultadoInicioSesion.Rechazado);
    }

    [Fact]
    public async Task Una_contrasena_correcta_con_el_sello_vigente_sigue_siendo_un_inicio_correcto()
    {
        var vigilancia = new VigilanciaAnotada();
        var (gestor, autenticacion, _, cuenta) = Montar(vigilancia: vigilancia);
        cuenta.PasswordHash = new PasswordHasher<ApplicationUser>().HashPassword(cuenta, "clave-introducida");

        var resultado = await gestor.PasswordSignInAsync(cuenta, "clave-introducida", isPersistent: false, lockoutOnFailure: false);

        resultado.Succeeded.Should().BeTrue();
        autenticacion.Emitido.Should().NotBeNull();
        vigilancia.Resultados.Should().Contain(ResultadoInicioSesion.Correcto);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_segundo_factor_correcto_con_el_sello_obsoleto_no_es_un_inicio_correcto(bool conTotp)
    {
        var vigilancia = new VigilanciaAnotada();
        var sellos = new SellosFalsos { EnBase = "sello-del-restablecimiento" };
        var (gestor, autenticacion, _, cuenta) = Montar(sellos: sellos, vigilancia: vigilancia, segundoFactorValido: true);
        autenticacion.PasoDosFactores = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, cuenta.Id.ToString())], IdentityConstants.TwoFactorUserIdScheme));

        var resultado = conTotp
            ? await gestor.TwoFactorAuthenticatorSignInAsync("123456", isPersistent: false, rememberClient: false)
            : await gestor.TwoFactorRecoveryCodeSignInAsync("codigo-de-recuperacion");

        resultado.Succeeded.Should().BeFalse();
        resultado.IsNotAllowed.Should().BeTrue();
        autenticacion.Emitido.Should().BeNull();
        vigilancia.Resultados.Should().NotContain(ResultadoInicioSesion.Correcto).And.Contain(ResultadoInicioSesion.Rechazado);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_segundo_factor_correcto_con_el_sello_vigente_sigue_siendo_un_inicio_correcto(bool conTotp)
    {
        var vigilancia = new VigilanciaAnotada();
        var (gestor, autenticacion, _, cuenta) = Montar(vigilancia: vigilancia, segundoFactorValido: true);
        autenticacion.PasoDosFactores = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, cuenta.Id.ToString())], IdentityConstants.TwoFactorUserIdScheme));

        var resultado = conTotp
            ? await gestor.TwoFactorAuthenticatorSignInAsync("123456", isPersistent: false, rememberClient: false)
            : await gestor.TwoFactorRecoveryCodeSignInAsync("codigo-de-recuperacion");

        resultado.Succeeded.Should().BeTrue();
        autenticacion.Emitido.Should().NotBeNull();
        vigilancia.Resultados.Should().Contain(ResultadoInicioSesion.Correcto);
    }

    /// <summary>
    /// #1831: tras el paso de Microsoft, el TOTP de TALVEG es un inicio interactivo y concede la marca de
    /// autenticación reciente; un código de recuperación no, porque Microsoft no la concede (decisión A de
    /// 2026-12-01) y el código de recuperación no es el TOTP de TALVEG. Tras la contraseña, sí la lleva.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Tras_Microsoft_solo_el_TOTP_de_TALVEG_concede_la_marca_de_autenticacion_reciente(bool conTotp, bool conMarca)
    {
        var (gestor, autenticacion, _, cuenta) = Montar(vigilancia: new VigilanciaAnotada(), segundoFactorValido: true);
        autenticacion.PasoDosFactores = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, cuenta.Id.ToString()), new Claim(ClaimTypes.AuthenticationMethod, AzureAdOptions.Esquema)],
            IdentityConstants.TwoFactorUserIdScheme));

        var resultado = conTotp
            ? await gestor.TwoFactorAuthenticatorSignInAsync("123456", isPersistent: false, rememberClient: false)
            : await gestor.TwoFactorRecoveryCodeSignInAsync("codigo-de-recuperacion");

        resultado.Succeeded.Should().BeTrue("control: se emite la sesión");
        autenticacion.Emitido!.HasClaim(c => c.Type == SignInManagerCuentaDesactivada.ClaimAutenticacionSesion).Should().Be(conMarca);
    }

    /// <summary>Decisión A de 2026-12-01: tras la contraseña de TALVEG, su TOTP también concede la marca.</summary>
    [Fact]
    public async Task Tras_la_contrasena_el_TOTP_de_TALVEG_concede_la_marca_de_autenticacion_reciente()
    {
        var (gestor, autenticacion, _, cuenta) = Montar(vigilancia: new VigilanciaAnotada(), segundoFactorValido: true);
        autenticacion.PasoDosFactores = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, cuenta.Id.ToString())], IdentityConstants.TwoFactorUserIdScheme));

        var resultado = await gestor.TwoFactorAuthenticatorSignInAsync("123456", isPersistent: false, rememberClient: false);

        resultado.Succeeded.Should().BeTrue("control: se emite la sesión");
        autenticacion.Emitido!.HasClaim(c => c.Type == SignInManagerCuentaDesactivada.ClaimAutenticacionSesion).Should().BeTrue();
    }

    /// <summary>
    /// Punto de la revisión C5: nulo contra nulo no puede contar como coincidencia, y la cuenta sin sello
    /// no es motivo para ir a la base.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Un_sello_vacio_nunca_es_vigente_y_no_consulta_la_base(string? sello)
    {
        var ambitos = new AmbitosQueNoSeUsan();
        var lectura = new SelloSeguridadCuenta(ambitos);

        (await lectura.EsVigenteAsync(Guid.NewGuid(), TenantPropietario, sello)).Should().BeFalse();

        ambitos.Creados.Should().Be(0);
    }

    [Fact]
    public async Task Un_inicio_rechazado_por_el_sello_no_revoca_la_sesion_de_la_cookie_que_iba_a_sustituir()
    {
        var sellos = new SellosFalsos();
        var (gestor, autenticacion, sesiones, cuenta) = Montar(sellos: sellos);
        await gestor.SignInAsync(cuenta, isPersistent: false);
        autenticacion.Cookie = autenticacion.Emitido;
        sellos.EnBase = "sello-del-restablecimiento";

        await gestor.SignInAsync(cuenta, isPersistent: false);

        sesiones.Revocadas.Should().BeEmpty("no hay sesión nueva que la sustituya");
    }

    [Fact]
    public async Task El_almacen_real_anota_el_sello_que_sustituye_y_la_lectura_devuelve_el_primero()
    {
        var sellos = new SelloSeguridadCuenta(null!);
        var cuenta = new ApplicationUser { Id = Guid.NewGuid(), SecurityStamp = "sello-de-la-cookie" };
        var almacen = new AlmacenUsuarios(
            new CaeManager.Infrastructure.Persistence.CaeManagerDbContext(
                new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<CaeManager.Infrastructure.Persistence.CaeManagerDbContext>().Options, new EphemeralDataProtectionProvider(), null!),
            null!, sellos: sellos);

        sellos.RotadoEnEstaPeticion(cuenta.Id, out _).Should().BeFalse();
        await almacen.SetSecurityStampAsync(cuenta, "primero");
        await almacen.SetSecurityStampAsync(cuenta, "segundo");

        cuenta.SecurityStamp.Should().Be("segundo");
        sellos.RotadoEnEstaPeticion(cuenta.Id, out var anterior).Should().BeTrue();
        anterior.Should().Be("sello-de-la-cookie");
        sellos.RotadoEnEstaPeticion(Guid.NewGuid(), out _).Should().BeFalse("cada cuenta lleva lo suyo");
    }

    [Fact]
    public async Task Iniciar_sesion_sobre_una_cookie_viva_revoca_la_sesion_que_sustituye()
    {
        var (gestor, autenticacion, sesiones, cuenta) = Montar();
        await gestor.SignInAsync(cuenta, isPersistent: false);
        var anterior = SignInManagerCuentaDesactivada.LeerSid(autenticacion.Emitido)!.Value;
        autenticacion.Cookie = autenticacion.Emitido;

        await gestor.SignInAsync(cuenta, isPersistent: false);

        sesiones.RevocadasPorCuenta.Should().Equal([(cuenta.Id, anterior)]);
        SignInManagerCuentaDesactivada.LeerSid(autenticacion.Emitido).Should().NotBe(anterior);
    }

    [Fact]
    public async Task Un_fallo_al_revocar_la_sesion_sustituida_no_impide_iniciar_sesion()
    {
        var (gestor, autenticacion, sesiones, cuenta) = Montar(new SesionesFalsas { RevocarLanza = true });
        await gestor.SignInAsync(cuenta, isPersistent: false);
        autenticacion.Cookie = autenticacion.Emitido;

        await gestor.SignInAsync(cuenta, isPersistent: false);

        sesiones.Registradas.Should().HaveCount(2);
        SignInManagerCuentaDesactivada.LeerSid(autenticacion.Emitido).Should().Be(sesiones.Registradas[1].Sid);
    }

    [Fact]
    public async Task La_cuenta_desactivada_no_registra_sesion()
    {
        var (gestor, autenticacion, sesiones, cuenta) = Montar();
        cuenta.LockoutEnd = DateTimeOffset.MaxValue;

        await gestor.SignInAsync(cuenta, isPersistent: false);

        sesiones.Registradas.Should().BeEmpty();
        autenticacion.Emitido.Should().BeNull();
    }

    [Fact]
    public async Task La_revalidacion_acepta_la_sesion_viva_y_rechaza_la_revocada()
    {
        var (gestor, autenticacion, sesiones, cuenta) = Montar();
        await gestor.SignInAsync(cuenta, isPersistent: false);
        var principal = autenticacion.Emitido!;

        (await gestor.ValidateSecurityStampAsync(principal)).Should().BeSameAs(cuenta);

        sesiones.Revocadas.Add(SignInManagerCuentaDesactivada.LeerSid(principal)!.Value);
        (await gestor.ValidateSecurityStampAsync(principal)).Should().BeNull();
    }

    [Fact]
    public async Task La_revalidacion_rechaza_la_cookie_sin_sid_sin_preguntar_a_la_base()
    {
        var (gestor, autenticacion, sesiones, cuenta) = Montar();
        await gestor.SignInAsync(cuenta, isPersistent: false);
        var identidad = (ClaimsIdentity)autenticacion.Emitido!.Identity!;
        identidad.RemoveClaim(identidad.FindFirst(SignInManagerCuentaDesactivada.ClaimSid));

        (await gestor.ValidateSecurityStampAsync(autenticacion.Emitido)).Should().BeNull();
        sesiones.Consultas.Should().Be(0);
    }

    [Fact]
    public async Task Cerrar_sesion_revoca_solo_esa_sesion_y_la_otra_sigue_viva()
    {
        var sesiones = new SesionesFalsas();
        var cuenta = Guid.NewGuid();
        var esta = Guid.NewGuid();
        var otra = Guid.NewGuid();
        var (http, mediador) = Peticion(cuenta, esta, sesiones, sesionPrivilegiada: null);

        await CierreSesionEnServidor.CerrarEstaSesionAsync(http, NullLogger.Instance);

        sesiones.Revocadas.Should().Equal([esta]);
        (await sesiones.EstaVigenteAsync(cuenta, otra)).Should().BeTrue();
        sesiones.CerradasTodas.Should().BeEmpty();
        mediador.Enviados.Should().BeEmpty("sin Sesión Privilegiada seleccionada no hay nada que cerrar");
    }

    [Fact]
    public async Task Cerrar_sesion_cierra_la_Sesion_Privilegiada_seleccionada_y_revoca_solo_el_sid_del_Actor_real()
    {
        var sesiones = new SesionesFalsas();
        var actorReal = Guid.NewGuid();
        var sid = Guid.NewGuid();
        var sesionPrivilegiada = Guid.NewGuid();
        var (http, mediador) = Peticion(actorReal, sid, sesiones, sesionPrivilegiada);

        await CierreSesionEnServidor.CerrarEstaSesionAsync(http, NullLogger.Instance);

        mediador.Enviados.OfType<CerrarSesionPrivilegiadaCommand>().Select(c => c.SesionPrivilegiadaId)
            .Should().Equal([sesionPrivilegiada]);
        sesiones.RevocadasPorCuenta.Should().Equal([(actorReal, sid)]);
        sesiones.CerradasTodas.Should().BeEmpty("el Usuario simulado no se toca");
    }

    [Fact]
    public async Task Un_fallo_al_cerrar_la_Sesion_Privilegiada_no_impide_revocar_la_sesion()
    {
        var sesiones = new SesionesFalsas();
        var cuenta = Guid.NewGuid();
        var sid = Guid.NewGuid();
        var (http, mediador) = Peticion(cuenta, sid, sesiones, Guid.NewGuid());
        mediador.Lanza = true;

        await CierreSesionEnServidor.CerrarEstaSesionAsync(http, NullLogger.Instance);

        sesiones.Revocadas.Should().Equal([sid]);
    }

    [Fact]
    public async Task Un_fallo_al_revocar_no_impide_cerrar_la_sesion_en_el_navegador()
    {
        var sesiones = new SesionesFalsas { RevocarLanza = true };
        var (http, _) = Peticion(Guid.NewGuid(), Guid.NewGuid(), sesiones, sesionPrivilegiada: null);

        var cerrar = () => CierreSesionEnServidor.CerrarEstaSesionAsync(http, NullLogger.Instance);

        await cerrar.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Cerrar_en_todos_los_dispositivos_cierra_todas_las_sesiones_de_la_cuenta()
    {
        var sesiones = new SesionesFalsas();
        var cuenta = Guid.NewGuid();
        var sesionPrivilegiada = Guid.NewGuid();
        var (http, mediador) = Peticion(cuenta, Guid.NewGuid(), sesiones, sesionPrivilegiada);

        await CierreSesionEnServidor.CerrarTodasLasSesionesAsync(http, NullLogger.Instance);

        sesiones.CerradasTodas.Should().Equal([cuenta]);
        mediador.Enviados.OfType<CerrarSesionPrivilegiadaCommand>().Should().ContainSingle();
    }

    [Fact]
    public async Task Cerrar_en_todos_los_dispositivos_no_oculta_un_fallo()
    {
        var sesiones = new SesionesFalsas { CerrarTodasLanza = true };
        var (http, _) = Peticion(Guid.NewGuid(), Guid.NewGuid(), sesiones, sesionPrivilegiada: null);

        var cerrar = () => CierreSesionEnServidor.CerrarTodasLasSesionesAsync(http, NullLogger.Instance);

        await cerrar.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Sin_cuenta_en_la_peticion_no_hace_nada()
    {
        var sesiones = new SesionesFalsas();
        var (http, mediador) = Peticion(Guid.NewGuid(), Guid.NewGuid(), sesiones, Guid.NewGuid());
        http.User = new ClaimsPrincipal(new ClaimsIdentity());

        await CierreSesionEnServidor.CerrarEstaSesionAsync(http, NullLogger.Instance);

        sesiones.Revocadas.Should().BeEmpty();
        mediador.Enviados.Should().BeEmpty();
    }

    private static (DefaultHttpContext Http, MediadorFalso Mediador) Peticion(
        Guid cuenta, Guid sid, SesionesFalsas sesiones, Guid? sesionPrivilegiada)
    {
        var mediador = new MediadorFalso();
        var servicios = new ServiceCollection()
            .AddSingleton<IRegistroSesionesUsuario>(sesiones)
            .AddSingleton<ISender>(mediador)
            .AddScoped<IClienteActivoSeleccionado>(_ => new SeleccionFalsa(sesionPrivilegiada))
            .BuildServiceProvider();
        var http = new DefaultHttpContext
        {
            RequestServices = servicios.CreateScope().ServiceProvider,
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, cuenta.ToString()), new Claim(SignInManagerCuentaDesactivada.ClaimSid, sid.ToString("N"))],
                "Identity.Application")),
        };
        return (http, mediador);
    }

    private const string ClaimSello = "AspNet.Identity.SecurityStamp";

    private static (SignInManagerCuentaDesactivada Gestor, AutenticacionFalsa Autenticacion, SesionesFalsas Sesiones, ApplicationUser Cuenta) Montar(SesionesFalsas? sesionesDePrueba = null, IPasswordHasher<ApplicationUser>? hasher = null, IVigilanciaInicioSesion? vigilancia = null, SellosFalsos? sellos = null, bool segundoFactorValido = false, IEstadoOperativoTenant? estadoOperativo = null)
    {
        var cuenta = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = "persona@example.test",
            TenantId = TenantPropietario,
            SecurityStamp = Guid.NewGuid().ToString(),
        };
        sellos ??= new SellosFalsos();
        sellos.EnBase ??= cuenta.SecurityStamp;
        var almacen = new AlmacenDeUnaCuenta(cuenta, sellos);
        var opciones = Opciones.Create(new IdentityOptions());
        var usuarios = segundoFactorValido
            ? new UsuariosConSegundoFactorValido(almacen, opciones)
            : new UserManager<ApplicationUser>(almacen, opciones, hasher ?? new PasswordHasher<ApplicationUser>(),
                [], [], new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), null!,
                NullLogger<UserManager<ApplicationUser>>.Instance);
        var autenticacion = new AutenticacionFalsa();
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton<IAuthenticationService>(autenticacion).BuildServiceProvider(),
        };
        var sesiones = sesionesDePrueba ?? new SesionesFalsas();
        var gestor = new SignInManagerCuentaDesactivada(usuarios, new HttpContextAccessor { HttpContext = http },
            new UserClaimsPrincipalFactory<ApplicationUser>(usuarios, opciones), opciones,
            NullLogger<SignInManager<ApplicationUser>>.Instance,
            new AuthenticationSchemeProvider(Opciones.Create(new AuthenticationOptions())),
            new DefaultUserConfirmation<ApplicationUser>(), vigilancia!, sesiones, new VerificacionContrasenaFicticia(usuarios.PasswordHasher), sellos, estadoOperativo ?? new EstadoOperativoFalso());
        return (gestor, autenticacion, sesiones, cuenta);
    }

    /// <summary>
    /// El segundo paso se pide según la cuenta, también sin ningún proveedor disponible.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_segundo_paso_depende_solo_de_que_la_cuenta_lo_tenga_activado(bool activado)
    {
        var (gestor, _, _, cuenta) = Montar();
        gestor.UserManager = new UsuariosSinProveedorDeSegundoFactor(cuenta);
        cuenta.TwoFactorEnabled = activado;

        (await gestor.IsTwoFactorEnabledAsync(cuenta)).Should().Be(activado);
    }

    private sealed class UsuariosSinProveedorDeSegundoFactor(ApplicationUser cuenta) : UserManager<ApplicationUser>(
        new AlmacenDeUnaCuenta(cuenta, new SellosFalsos()), Opciones.Create(new IdentityOptions()), new PasswordHasher<ApplicationUser>(), [], [],
        new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), null!, NullLogger<UserManager<ApplicationUser>>.Instance)
    {
        public override bool SupportsUserTwoFactor => true;
        public override Task<bool> GetTwoFactorEnabledAsync(ApplicationUser user) => Task.FromResult(user.TwoFactorEnabled);
        public override Task<IList<string>> GetValidTwoFactorProvidersAsync(ApplicationUser user) => Task.FromResult<IList<string>>([]);
    }

    /// <summary>La base y el rastro de la petición; las rotaciones del almacén falso los mantienen al día.</summary>
    private sealed class SellosFalsos : ISelloSeguridadCuenta
    {
        private readonly Dictionary<Guid, string?> _anteriores = [];
        public string? EnBase { get; set; }
        public bool CuentaAusente { get; set; }
        public Action? AlLeer { get; set; }

        public Task<bool> EsVigenteAsync(Guid usuarioId, Guid tenantPropietarioId, string? sello, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(sello)) return Task.FromResult(false);
            AlLeer?.Invoke();
            return Task.FromResult(!CuentaAusente && sello == EnBase);
        }

        public void AnotarRotacion(Guid usuarioId, string? selloAnterior) => _anteriores.TryAdd(usuarioId, selloAnterior);

        public bool RotadoEnEstaPeticion(Guid usuarioId, out string? selloAnterior) =>
            _anteriores.TryGetValue(usuarioId, out selloAnterior);
    }

    /// <summary>TOTP y código de recuperación aciertan; lo que se prueba es lo que pasa después.</summary>
    private sealed class UsuariosConSegundoFactorValido(IUserStore<ApplicationUser> almacen, IOptions<IdentityOptions> opciones)
        : UserManager<ApplicationUser>(almacen, opciones, new PasswordHasher<ApplicationUser>(), [], [],
            new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), null!, NullLogger<UserManager<ApplicationUser>>.Instance)
    {
        public override Task<bool> VerifyTwoFactorTokenAsync(ApplicationUser user, string tokenProvider, string token) => Task.FromResult(true);
        public override Task<IdentityResult> RedeemTwoFactorRecoveryCodeAsync(ApplicationUser user, string code) => Task.FromResult(IdentityResult.Success);
    }

    /// <summary>Para comprobar que el camino no llega a la base: abrir un ámbito ya es un fallo.</summary>
    private sealed class AmbitosQueNoSeUsan : IServiceScopeFactory
    {
        public int Creados { get; private set; }

        public IServiceScope CreateScope()
        {
            Creados++;
            throw new InvalidOperationException("un sello vacío no se consulta");
        }
    }

    private sealed class VigilanciaAnotada : IVigilanciaInicioSesion
    {
        public List<ResultadoInicioSesion> Resultados { get; } = [];
        public Task<bool> PermiteOrigenAsync(Guid usuarioId, Guid tenantId, CancellationToken ct = default) => Task.FromResult(true);
        public Task RegistrarAsync(Guid? usuarioId, Guid? tenantId, MetodoInicioSesion metodo, ResultadoInicioSesion resultado,
            SenalesInicioSesion senalesConocidas = SenalesInicioSesion.Ninguna, CancellationToken ct = default)
        {
            Resultados.Add(resultado);
            return Task.CompletedTask;
        }
        public Task<ResultadoNoHeSidoYo> ConfirmarNoHeSidoYoAsync(string usuarioId, string codigo, CancellationToken ct = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Un_Tenant_suspendido_no_inicia_sesion_ni_emite_ni_revalida()
    {
        var estado = new EstadoOperativoFalso();
        var (gestor, autenticacion, _, cuenta) = Montar(estadoOperativo: estado);
        estado.Suspendido = cuenta.TenantId;

        await gestor.SignInWithClaimsAsync(cuenta, null, []);

        autenticacion.Emitido.Should().BeNull();
        (await gestor.ValidateSecurityStampAsync(cuenta, cuenta.SecurityStamp)).Should().BeFalse();
        (await gestor.CanSignInAsync(cuenta)).Should().BeFalse();
    }

    [Fact]
    public async Task Un_Tenant_suspendido_no_continua_un_inicio_de_sesion_de_dos_pasos()
    {
        var estado = new EstadoOperativoFalso();
        var (gestor, autenticacion, _, cuenta) = Montar(estadoOperativo: estado);
        autenticacion.PasoDosFactores = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, cuenta.Id.ToString())], "dos-pasos"));
        (await gestor.GetTwoFactorAuthenticationUserAsync()).Should().BeSameAs(cuenta, "control: sin suspender, la cookie de dos pasos vale");

        estado.Suspendido = cuenta.TenantId;

        (await gestor.GetTwoFactorAuthenticationUserAsync()).Should().BeNull();
    }

    [Fact]
    public async Task El_circuito_de_una_Sesion_Privilegiada_cae_si_se_suspende_el_Tenant_de_origen()
    {
        var origen = Guid.NewGuid();
        var estado = new EstadoOperativoFalso { Suspendido = origen };
        var principal = PrincipalDeActorReal(new Claim(TenantClaimsPrincipalFactory.TipoClaimTenantId, origen.ToString()));

        (await VigenciaEnSesionPrivilegiada(estado).SigueVigenteAsync(principal)).Should().BeFalse();
        (await VigenciaEnSesionPrivilegiada(estado).PrincipalVigenteAsync(principal)).Should().BeNull();
    }

    [Fact]
    public async Task El_circuito_de_una_Sesion_Privilegiada_cae_si_no_puede_leer_el_Tenant_de_origen()
    {
        var principal = PrincipalDeActorReal();

        (await VigenciaEnSesionPrivilegiada(new EstadoOperativoFalso()).SigueVigenteAsync(principal)).Should().BeFalse();
    }

    // Con sello y cuenta legibles: sin el corte, la vigencia llegaría a la base, que aquí es nula.
    private static ClaimsPrincipal PrincipalDeActorReal(params Claim[] extra)
    {
        var claims = new IdentityOptions().ClaimsIdentity;
        return new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(claims.SecurityStampClaimType, "SELLO"), new Claim(claims.UserIdClaimType, Guid.NewGuid().ToString()), .. extra], "cookie"));
    }

    // Sin base ni gestor: ambos cortes deben ocurrir antes de consultar el sello.
    private static VigenciaSesionCuenta VigenciaEnSesionPrivilegiada(IEstadoOperativoTenant estado) => new(
        new SeleccionPrivilegiada(), null!, null!, null!, Opciones.Create(new IdentityOptions()), estado,
        NullLogger<VigenciaSesionCuenta>.Instance);

    private sealed class SeleccionPrivilegiada : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada { get; } = Guid.NewGuid();
    }

    private sealed class EstadoOperativoFalso : IEstadoOperativoTenant
    {
        public Guid? Suspendido { get; set; }

        public Task<bool> EstaSuspendidoAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(tenantId == Suspendido);
    }

    private sealed class SesionesFalsas : IRegistroSesionesUsuario
    {
        public List<(Guid UsuarioId, Guid TenantId, Guid Sid)> Registradas { get; } = [];
        public List<Guid> Revocadas { get; } = [];
        public List<(Guid UsuarioId, Guid Sid)> RevocadasPorCuenta { get; } = [];
        public List<Guid> CerradasTodas { get; } = [];
        public int Consultas { get; private set; }
        public List<(Guid UsuarioId, Guid Sid)> ConsultasPorCuenta { get; } = [];
        public bool RevocarLanza { get; init; }
        public bool CerrarTodasLanza { get; init; }

        public Task RegistrarAsync(Guid usuarioId, Guid tenantPropietarioId, Guid sid, CancellationToken ct = default)
        {
            Registradas.Add((usuarioId, tenantPropietarioId, sid));
            return Task.CompletedTask;
        }

        public Task<bool> EstaVigenteAsync(Guid usuarioId, Guid sid, CancellationToken ct = default)
        {
            Consultas++;
            ConsultasPorCuenta.Add((usuarioId, sid));
            return Task.FromResult(!Revocadas.Contains(sid));
        }

        public Task<bool> RevocarAsync(Guid usuarioId, Guid sid, CancellationToken ct = default)
        {
            if (RevocarLanza) throw new InvalidOperationException("fallo simulado");
            Revocadas.Add(sid);
            RevocadasPorCuenta.Add((usuarioId, sid));
            return Task.FromResult(true);
        }

        public Task<int> CerrarTodasAsync(Guid usuarioId, CancellationToken ct = default)
        {
            if (CerrarTodasLanza) throw new InvalidOperationException("fallo simulado");
            CerradasTodas.Add(usuarioId);
            return Task.FromResult(1);
        }

        public Task<int> CerrarLasDemasAsync(Guid usuarioId, Guid? sidConservada, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class SeleccionFalsa(Guid? sesionPrivilegiada) : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => sesionPrivilegiada is null ? null : Guid.NewGuid();
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => sesionPrivilegiada;
    }

    private sealed class MediadorFalso : ISender
    {
        public List<object> Enviados { get; } = [];
        public bool Lanza { get; set; }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviados.Add(request);
            if (Lanza) throw new InvalidOperationException("fallo simulado");
            return Task.FromResult((TResponse)(object)Result.Exito());
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    /// <summary>La cookie emitida y, si se fija, la cookie con la que llega la petición.</summary>
    private sealed class AutenticacionFalsa : IAuthenticationService
    {
        public ClaimsPrincipal? Emitido { get; private set; }
        public ClaimsPrincipal? Cookie { get; set; }
        public ClaimsPrincipal? PasoDosFactores { get; set; }

        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme)
        {
            var principal = scheme == IdentityConstants.TwoFactorUserIdScheme ? PasoDosFactores : Cookie;
            return Task.FromResult(principal is null
                ? AuthenticateResult.NoResult()
                : AuthenticateResult.Success(new AuthenticationTicket(principal, new AuthenticationProperties(), scheme ?? "Identity.Application")));
        }

        public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties)
        {
            Emitido = principal;
            return Task.CompletedTask;
        }

        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
    }

    private sealed class AlmacenDeUnaCuenta(ApplicationUser cuenta, SellosFalsos sellos) : IUserSecurityStampStore<ApplicationUser>, IUserLockoutStore<ApplicationUser>, IUserPasswordStore<ApplicationUser>
    {
        public Task SetPasswordHashAsync(ApplicationUser user, string? passwordHash, CancellationToken ct) => throw new NotSupportedException();
        public Task<string?> GetPasswordHashAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.PasswordHash);
        public Task<bool> HasPasswordAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.PasswordHash is not null);
        public Task<DateTimeOffset?> GetLockoutEndDateAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.LockoutEnd);
        public Task SetLockoutEndDateAsync(ApplicationUser user, DateTimeOffset? lockoutEnd, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> IncrementAccessFailedCountAsync(ApplicationUser user, CancellationToken ct) => throw new NotSupportedException();
        public Task ResetAccessFailedCountAsync(ApplicationUser user, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> GetAccessFailedCountAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(0);
        public Task<bool> GetLockoutEnabledAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.LockoutEnabled);
        public Task SetLockoutEnabledAsync(ApplicationUser user, bool enabled, CancellationToken ct) => throw new NotSupportedException();
        public void Dispose() { }
        public Task<string> GetUserIdAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.Id.ToString());
        public Task<string?> GetUserNameAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.UserName);
        public Task SetUserNameAsync(ApplicationUser user, string? userName, CancellationToken ct) => throw new NotSupportedException();
        public Task<string?> GetNormalizedUserNameAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.NormalizedUserName);
        public Task SetNormalizedUserNameAsync(ApplicationUser user, string? normalizedName, CancellationToken ct) { user.NormalizedUserName = normalizedName; return Task.CompletedTask; }
        public Task<IdentityResult> CreateAsync(ApplicationUser user, CancellationToken ct) => throw new NotSupportedException();
        public Task<IdentityResult> UpdateAsync(ApplicationUser user, CancellationToken ct)
        {
            sellos.EnBase = user.SecurityStamp;
            return Task.FromResult(IdentityResult.Success);
        }
        public Task<IdentityResult> DeleteAsync(ApplicationUser user, CancellationToken ct) => throw new NotSupportedException();
        public Task<ApplicationUser?> FindByIdAsync(string userId, CancellationToken ct) =>
            Task.FromResult(userId == cuenta.Id.ToString() ? cuenta : null);
        public Task<ApplicationUser?> FindByNameAsync(string normalizedUserName, CancellationToken ct) =>
            Task.FromResult(normalizedUserName == cuenta.UserName?.ToUpperInvariant() ? cuenta : null);
        public Task SetSecurityStampAsync(ApplicationUser user, string stamp, CancellationToken ct)
        {
            sellos.AnotarRotacion(user.Id, user.SecurityStamp);
            user.SecurityStamp = stamp;
            return Task.CompletedTask;
        }
        public Task<string?> GetSecurityStampAsync(ApplicationUser user, CancellationToken ct) => Task.FromResult(user.SecurityStamp);
    }
}
