using System.Data.Common;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using CaeManager.Application.Common;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Web.Components.Account.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Opciones = Microsoft.Extensions.Options.Options;

namespace CaeManager.IntegrationTests.Identity;

/// <summary>
/// Identity/EF reales contra PostgreSQL para el incremento de DECISIÓN D
/// (restablecer/cambiar contraseña, doble envío): consolidar
/// <c>DebeCambiarContrasena</c> en la MISMA actualización que la contraseña
/// (sin un <c>UpdateAsync</c> separado), sobre <c>RestablecerContrasena</c> y
/// <c>CambiarContrasena</c>.
///
/// <para>
/// Se instancian las páginas reales y se invocan por reflexión
/// <c>OnInitialized[Async]</c>/<c>GuardarAsync</c>/<c>CambiarContrasenaAsync</c>
/// — mismo patrón que
/// <c>SelectorTemaGuardadoTrasEscrituraConcurrenteTests</c>: no hace falta
/// renderer (ninguno de los dos métodos llama a <c>StateHasChanged</c>), y así
/// se ejercita el código de producción tal cual, con un <c>UserManager</c>
/// real contra Postgres real (no el <c>AlmacenFalso</c> en memoria de
/// <c>CaeManager.Web.Tests</c>) — necesario porque lo que hay que demostrar es
/// PERSISTENCIA real (una relectura desde un <c>DbContext</c> nuevo, no el
/// mismo objeto en memoria) y el comportamiento real de tokens de un solo uso
/// de Identity 10.0.11, no solo lo que hace el código C# de la página.
/// </para>
///
/// <para>
/// El cerrojo de servidor (<c>credencial:{userId}</c>) NO se ejercita aquí con
/// Postgres real — <c>EleccionLiderPostgresServiceTests</c> ya prueba la
/// exclusión entre réplicas, y no se duplica. Aquí se usa un cerrojo de
/// prueba que siempre concede, para poder atribuir cualquier fallo a Identity
/// o al código de la página, nunca al cerrojo.
/// </para>
///
/// <para>
/// La revocación de sesiones (ASVS 4.0.3 V3.3.3) tampoco se ejercita con la
/// implementación real: va con un doble que anota la llamada
/// (<c>SesionesAnotadas</c>), para demostrar que la página la pide solo cuando la
/// credencial cambia. El <c>RegistroSesionesUsuario</c> real no cabe en este
/// arnés por dos motivos: aquí no hay Tenant firmado ni
/// <c>TenantRlsConnectionInterceptor</c>, y <c>app_revocar_sesiones_de_cuenta</c>
/// exige contexto firmado; y rota el sello con su propio UPDATE de
/// <c>AspNetUsers</c>, que falsearía el recuento de una sola escritura que estos
/// tests miden sobre la página. La implementación real la mide
/// <c>RegistroSesionesUsuarioBajoRuntimeTests</c>.
/// </para>
/// </summary>
public class RestablecerYCambiarContrasenaTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private ServiceProvider _servicios = null!;
    private InterceptorConteoGuardadosAspNetUsers _interceptorUpdates = null!;
    private InterceptorConteoUpdatesRealesAspNetUsers _interceptorSql = null!;
    private readonly SesionesAnotadas _sesiones = new();

    public async Task InitializeAsync()
    {
        var servicios = new ServiceCollection();
        servicios.AddLogging();
        servicios.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());

        // AspNetUsers no lleva filtro global de tenant (ver ApplicationUser.TenantId),
        // pero CaeManagerDbContext exige la dependencia igual para el resto de
        // entidades — ninguno de los caminos bajo prueba la consulta.
        servicios.AddSingleton<ITenantActual>(new SinTenantActual());

        _interceptorUpdates = new InterceptorConteoGuardadosAspNetUsers();
        _interceptorSql = new InterceptorConteoUpdatesRealesAspNetUsers();
        servicios.AddDbContext<CaeManagerDbContext>(opciones => opciones
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(_interceptorUpdates, _interceptorSql));

        servicios.AddScoped<PuertaAccesoDatos>();
        servicios.AddSingleton<IRegistroSesionesUsuario>(_sesiones);

        servicios.AddIdentityCore<ApplicationUser>()
            .AddEntityFrameworkStores<CaeManagerDbContext>()
            .AddDefaultTokenProviders();

        _servicios = servicios.BuildServiceProvider();

        using var ambito = _servicios.CreateScope();
        var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        await contexto.Database.MigrateAsync();
        _interceptorUpdates.Reiniciar();
        _interceptorSql.Reiniciar();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    /// <summary>
    /// Reproduce el hueco que la DECISIÓN D cierra: <c>ResetPasswordAsync</c>
    /// tuvo éxito y luego se pierde el enlace por reutilizar el mismo token.
    /// La página real, invocada dos veces con ámbitos (scopes) independientes
    /// — como dos peticiones HTTP reales con el mismo enlace de correo — para
    /// que el segundo intento relea el usuario desde Postgres, no desde el
    /// objeto en memoria del primero.
    ///
    /// <para>
    /// <b>Sensibilidad de la aserción de consolidación</b> (verificada a mano:
    /// verde → mutación → rojo por el motivo esperado → revertir): quitar
    /// «<c>_usuario.DebeCambiarContrasena = false;</c>» de
    /// <c>RestablecerContrasena.razor.cs</c> (manteniendo retirado el segundo
    /// <c>UpdateAsync</c>) hace que la aserción
    /// <c>DebeCambiarContrasena.Should().BeFalse()</c> de abajo falle con
    /// <c>true</c> — exactamente el estado parcial que la consolidación
    /// elimina.
    /// </para>
    /// </summary>
    [Fact]
    public async Task Restablecer_con_el_mismo_token_dos_veces_la_segunda_falla_por_InvalidToken_sin_afectar_el_primer_exito()
    {
        const string ContrasenaNuevaPrimerIntento = "Passw0rd!2024";
        const string ContrasenaNuevaSegundoIntento = "OtraDistinta9!";

        using var ambitoSiembra = _servicios.CreateScope();
        var usuario = await CrearUsuarioAsync(ambitoSiembra.ServiceProvider);
        var token = await ambitoSiembra.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>()
            .GeneratePasswordResetTokenAsync(usuario);
        var codigo = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));

        // Primer "request": el código de producción tal cual, con el token
        // recién emitido — tiene que tener éxito.
        var cerrojo1 = new CerrojoSiempreConcedidoFalso();
        using (var ambito1 = _servicios.CreateScope())
        {
            var pagina1 = CrearRestablecer(ambito1.ServiceProvider, usuario.Id, codigo, cerrojo1);
            InvocarSync(pagina1, "OnInitialized");
            await InvocarAsync(pagina1, "OnInitializedAsync");
            RellenarEntrada(pagina1, ContrasenaNuevaPrimerIntento);
            _interceptorUpdates.Reiniciar();
            _interceptorSql.Reiniciar();
            await InvocarAsync(pagina1, "GuardarAsync");

            LeerCampo<bool>(pagina1, "_enlaceInvalido").Should().BeFalse(
                "el primer intento con un token recién emitido tiene que tener éxito");
            LeerCampo<bool>(pagina1, "_completado").Should().BeTrue();
        }
        cerrojo1.ClaveRecibida.Should().Be($"credencial:{usuario.Id}",
            "la clave compartida con CambiarContrasena — y explícitamente NO con verificar-2fa:{userId}");
        _sesiones.DemasCerradas.Should().Equal([usuario.Id],
            "restablecer revoca las filas antes de cambiar la credencial, sin rotar el sello del que depende el token");
        _sesiones.CerradasTodas.Should().Equal([usuario.Id],
            "restablecer con éxito revoca todas las sesiones de la cuenta (ASVS 4.0.3 V3.3.3)");

        // HUECO B (revisión de #657): la consolidación de DebeCambiarContrasena
        // tiene que dejar UNA sola escritura de AspNetUsers por éxito. Sensible
        // a la regresión que reintroduce un UpdateAsync separado para la
        // bandera: ese estado parcial dejaría 2 comandos en vez de 1.
        _interceptorUpdates.Rondas.Should().HaveCount(1,
            "el éxito tiene que persistir la contraseña y DebeCambiarContrasena en la MISMA actualización, " +
            "no en dos UpdateAsync separados");
        _interceptorUpdates.Rondas[0].PasswordHashModificado.Should().BeTrue();
        _interceptorUpdates.Rondas[0].DebeCambiarContrasenaModificado.Should().BeTrue(
            "esa única ronda tiene que incluir a la vez el hash de contraseña y la bandera consolidada");
        // Complemento pedido por Codex al revisar este incremento: el SaveChangesInterceptor
        // de arriba demuestra la RONDA planificada por el ChangeTracker, no la ejecución SQL
        // física — Npgsql EF Core 10.0.3 no usa DbBatch para este flujo (NpgsqlModificationCommandBatch
        // hereda de ReaderModificationCommandBatch y ejecuta el lote con ExecuteReaderAsync, no
        // ExecuteNonQueryAsync), así que el UPDATE real se observa en ReaderExecuted[Async].
        _interceptorSql.Conteo.Should().Be(1,
            "tiene que haber exactamente un UPDATE real de AspNetUsers ejecutado contra Postgres, " +
            "no uno por la contraseña y otro separado por DebeCambiarContrasena");

        string securityStampTrasExito;
        using (var ambitoVerificacion1 = _servicios.CreateScope())
        {
            var userManagerVerificacion = ambitoVerificacion1.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var usuarioTrasExito = await userManagerVerificacion.FindByIdAsync(usuario.Id.ToString());
            (await userManagerVerificacion.CheckPasswordAsync(usuarioTrasExito!, ContrasenaNuevaPrimerIntento)).Should().BeTrue(
                "ResetPasswordAsync tuvo éxito: la contraseña nueva tiene que verificar contra Identity real, releída desde una BD nueva");
            usuarioTrasExito!.DebeCambiarContrasena.Should().BeFalse(
                "CONSOLIDACIÓN: la bandera se fija ANTES de ResetPasswordAsync sobre la misma instancia de " +
                "la cuenta releída, así que Identity la persiste en la MISMA actualización que la contraseña, sin un " +
                "UpdateAsync separado. Sensible a la regresión que quita ese adelanto: ver el comentario de la clase.");
            securityStampTrasExito = usuarioTrasExito.SecurityStamp!;
        }

        // Segundo "request": el MISMO código, ámbito nuevo — como una segunda
        // pestaña que llegó con el mismo enlace de correo. El SecurityStamp ya
        // rotó en el primer éxito, así que el token embebido deja de
        // verificar. Esto es lo que convierte la hipótesis de "token de un
        // solo uso" de Identity 10.0.11 en FACT.
        using (var ambito2 = _servicios.CreateScope())
        {
            var pagina2 = CrearRestablecer(ambito2.ServiceProvider, usuario.Id, codigo);
            InvocarSync(pagina2, "OnInitialized");
            await InvocarAsync(pagina2, "OnInitializedAsync");
            RellenarEntrada(pagina2, ContrasenaNuevaSegundoIntento);
            await InvocarAsync(pagina2, "GuardarAsync");

            LeerCampo<bool>(pagina2, "_enlaceInvalido").Should().BeTrue(
                "el segundo intento con el token ya consumido tiene que caer en el camino de enlace inválido " +
                "— ese camino en producción solo se toma cuando el código de Identity es \"InvalidToken\"");
            LeerCampo<bool>(pagina2, "_completado").Should().BeFalse();
        }
        _sesiones.CerradasTodas.Should().Equal([usuario.Id], "un enlace ya gastado no vuelve a revocar nada");
        _sesiones.DemasCerradas.Should().Equal([usuario.Id], "un enlace ya gastado tampoco revoca antes de intentarlo");

        // Prueba directa del código EXACTO de Identity, sin pasar por la
        // página (que no expone el código, solo la decisión que toma con él).
        using (var ambitoCodigo = _servicios.CreateScope())
        {
            var userManagerCodigo = ambitoCodigo.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var usuarioParaCodigo = await userManagerCodigo.FindByIdAsync(usuario.Id.ToString());
            var resultadoDirecto = await userManagerCodigo.ResetPasswordAsync(usuarioParaCodigo!, token, "OtraMas123!Segura");
            resultadoDirecto.Succeeded.Should().BeFalse();
            resultadoDirecto.Errors.Should().Contain(e => e.Code == "InvalidToken",
                "el mismo token, reutilizado tras un reset exitoso que rotó el SecurityStamp, tiene que fallar " +
                "con este código exacto de IdentityErrorDescriber — la FACT que sostiene _enlaceInvalido");
        }

        using var ambitoVerificacion2 = _servicios.CreateScope();
        var userManagerFinal = ambitoVerificacion2.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var usuarioFinal = await userManagerFinal.FindByIdAsync(usuario.Id.ToString());
        (await userManagerFinal.CheckPasswordAsync(usuarioFinal!, ContrasenaNuevaPrimerIntento)).Should().BeTrue(
            "ningún intento fallido posterior puede haber cambiado la contraseña que dejó el primer éxito");
        (await userManagerFinal.CheckPasswordAsync(usuarioFinal!, ContrasenaNuevaSegundoIntento)).Should().BeFalse();
        usuarioFinal!.SecurityStamp.Should().Be(securityStampTrasExito,
            "un intento rechazado por InvalidToken no llega a persistir nada: el SecurityStamp no puede rotar de nuevo");
        usuarioFinal.DebeCambiarContrasena.Should().BeFalse();
    }

    /// <summary>
    /// Mismo patrón que el test de arriba, para <c>CambiarContrasena.razor</c>:
    /// dos cambios seguidos con la MISMA "contraseña actual" (la que dejó de
    /// serlo tras el primer éxito). <c>ChangePasswordAsync</c> rechaza el
    /// segundo con <c>PasswordMismatch</c> sin ayuda de ningún cerrojo — el
    /// cerrojo compartido con <c>RestablecerContrasena</c> protege el doble
    /// envío desde dos pestañas simultáneas (probado en
    /// <c>EleccionLiderPostgresServiceTests</c>), no este caso secuencial.
    ///
    /// <para>
    /// <b>Sensibilidad de la aserción de consolidación</b> (verificada a mano):
    /// quitar «<c>usuario.DebeCambiarContrasena = false;</c>» de
    /// <c>CambiarContrasena.razor</c> (manteniendo retirado el segundo
    /// <c>UpdateAsync</c>) hace que <c>DebeCambiarContrasena.Should().BeFalse()</c>
    /// de abajo falle con <c>true</c>.
    /// </para>
    /// </summary>
    [Fact]
    public async Task Cambiar_dos_veces_seguidas_con_la_misma_contrasena_actual_la_segunda_falla_por_PasswordMismatch()
    {
        const string ContrasenaActual = "Passw0rd!2024";
        const string ContrasenaNuevaPrimerIntento = "Nueva12345!Segura";
        const string ContrasenaNuevaSegundoIntento = "OtraNueva99!";

        using var ambitoSiembra = _servicios.CreateScope();
        var userManagerSiembra = ambitoSiembra.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var usuario = new ApplicationUser
        {
            UserName = $"{Guid.NewGuid():N}@x.test",
            Email = $"{Guid.NewGuid():N}@x.test",
            NombreCompleto = "Usuario de prueba",
            TenantId = Guid.NewGuid(),
            DebeCambiarContrasena = true,
        };
        (await userManagerSiembra.CreateAsync(usuario, ContrasenaActual)).Succeeded.Should().BeTrue();

        // Primer "request": cambio correcto con la contraseña actual real.
        var cerrojo1 = new CerrojoSiempreConcedidoFalso();
        using (var ambito1 = _servicios.CreateScope())
        {
            var pagina1 = CrearCambiar(ambito1.ServiceProvider, usuario.Id, cerrojo1);
            InvocarSync(pagina1, "OnInitialized");
            RellenarEntradaCambio(pagina1, ContrasenaActual, ContrasenaNuevaPrimerIntento);
            _interceptorUpdates.Reiniciar();
            _interceptorSql.Reiniciar();
            await InvocarAsync(pagina1, "CambiarContrasenaAsync");

            LeerCampo<string?>(pagina1, "mensajeError").Should().BeNull(
                "el primer cambio, con la contraseña actual real, tiene que tener éxito");
        }
        cerrojo1.ClaveRecibida.Should().Be($"credencial:{usuario.Id}",
            "la clave compartida con RestablecerContrasena — y explícitamente NO con verificar-2fa:{userId}");
        _sesiones.DemasCerradas.Should().Equal([usuario.Id, usuario.Id],
            "cambiar la contraseña con éxito revoca las demás sesiones de la cuenta, antes y después (ASVS 4.0.3 V3.3.3)");

        // HUECO B (revisión de #657): mismo razonamiento que en Restablecer —
        // una sola escritura de AspNetUsers por éxito.
        _interceptorUpdates.Rondas.Should().HaveCount(1,
            "el éxito tiene que persistir la contraseña y DebeCambiarContrasena en la MISMA actualización, " +
            "no en dos UpdateAsync separados");
        _interceptorUpdates.Rondas[0].PasswordHashModificado.Should().BeTrue();
        _interceptorUpdates.Rondas[0].DebeCambiarContrasenaModificado.Should().BeTrue(
            "esa única ronda tiene que incluir a la vez el hash de contraseña y la bandera consolidada");
        // Complemento pedido por Codex al revisar este incremento — mismo razonamiento que en Restablecer.
        _interceptorSql.Conteo.Should().Be(1,
            "tiene que haber exactamente un UPDATE real de AspNetUsers ejecutado contra Postgres, " +
            "no uno por la contraseña y otro separado por DebeCambiarContrasena");

        string securityStampTrasExito;
        using (var ambitoVerificacion1 = _servicios.CreateScope())
        {
            var userManagerVerificacion = ambitoVerificacion1.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var usuarioTrasExito = await userManagerVerificacion.FindByIdAsync(usuario.Id.ToString());
            (await userManagerVerificacion.CheckPasswordAsync(usuarioTrasExito!, ContrasenaNuevaPrimerIntento)).Should().BeTrue(
                "ChangePasswordAsync tuvo éxito: la contraseña nueva tiene que verificar contra Identity real, releída desde una BD nueva");
            usuarioTrasExito!.DebeCambiarContrasena.Should().BeFalse(
                "CONSOLIDACIÓN: mismo razonamiento que en RestablecerContrasena — la bandera se fija ANTES de " +
                "ChangePasswordAsync sobre la misma instancia, así que Identity la persiste en la MISMA " +
                "actualización que la contraseña.");
            securityStampTrasExito = usuarioTrasExito.SecurityStamp!;
        }

        // Segundo "request": la MISMA "contraseña actual" que el primer
        // cambio ya invalidó.
        using (var ambito2 = _servicios.CreateScope())
        {
            var pagina2 = CrearCambiar(ambito2.ServiceProvider, usuario.Id);
            InvocarSync(pagina2, "OnInitialized");
            RellenarEntradaCambio(pagina2, ContrasenaActual, ContrasenaNuevaSegundoIntento);
            await InvocarAsync(pagina2, "CambiarContrasenaAsync");

            LeerCampo<string?>(pagina2, "mensajeError").Should().NotBeNull(
                "la \"contraseña actual\" del segundo intento ya no es la contraseña real de la cuenta");
        }
        _sesiones.DemasCerradas.Should().Equal([usuario.Id, usuario.Id], "un cambio rechazado no vuelve a revocar nada");

        // Prueba directa del código EXACTO de Identity, sin pasar por la
        // página (que no expone el código, solo la descripción).
        using (var ambitoCodigo = _servicios.CreateScope())
        {
            var userManagerCodigo = ambitoCodigo.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var usuarioParaCodigo = await userManagerCodigo.FindByIdAsync(usuario.Id.ToString());
            var resultadoDirecto = await userManagerCodigo.ChangePasswordAsync(usuarioParaCodigo!, ContrasenaActual, "OtraMas123!Segura");
            resultadoDirecto.Succeeded.Should().BeFalse();
            resultadoDirecto.Errors.Should().Contain(e => e.Code == "PasswordMismatch",
                "la contraseña \"actual\" ya dejó de serlo tras el primer cambio exitoso — este es el código " +
                "exacto de IdentityErrorDescriber para ese rechazo");
        }

        using var ambitoVerificacion2 = _servicios.CreateScope();
        var userManagerFinal = ambitoVerificacion2.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var usuarioFinal = await userManagerFinal.FindByIdAsync(usuario.Id.ToString());
        (await userManagerFinal.CheckPasswordAsync(usuarioFinal!, ContrasenaNuevaPrimerIntento)).Should().BeTrue(
            "el segundo intento (rechazado) no puede haber cambiado la contraseña que dejó el primero");
        (await userManagerFinal.CheckPasswordAsync(usuarioFinal!, ContrasenaNuevaSegundoIntento)).Should().BeFalse();
        usuarioFinal!.SecurityStamp.Should().Be(securityStampTrasExito,
            "un intento rechazado por PasswordMismatch no llega a persistir nada: el SecurityStamp no puede rotar de nuevo");
        usuarioFinal.DebeCambiarContrasena.Should().BeFalse();
    }

    /// <summary>
    /// HUECO A (revisión de #657, Codex): el <c>userId</c> viaja sin cifrar en
    /// la URL del enlace, así que cualquiera puede construir uno con un
    /// <c>userId</c> real y un <c>code</c> inventado. Antes de este arreglo el
    /// cerrojo <c>credencial:{userId}</c> se adquiría ANTES de que
    /// <c>ResetPasswordAsync</c> decidiera que el token no era válido — una
    /// interferencia momentánea contra el titular real. La prevalidación con
    /// <c>VerifyUserTokenAsync</c> tiene que rechazar el token sin haber
    /// intentado adquirir el cerrojo ni una sola vez.
    ///
    /// <para>
    /// <b>Sensibilidad</b>: con un token inventado, la validación de
    /// <c>OnInitializedAsync</c> ya deja la página sin cuenta y <c>GuardarAsync</c>
    /// sale antes del cerrojo. Este test solo se pone en rojo si se quitan a la vez
    /// esa validación y la prevalidación de <c>GuardarAsync</c>. La prevalidación
    /// de <c>GuardarAsync</c> por separado la fija el test bUnit
    /// <c>Restablecer_si_el_enlace_se_invalida_tras_abrir_el_formulario_no_revoca_sesiones</c>.
    /// </para>
    /// </summary>
    [Fact]
    public async Task Restablecer_con_token_invalido_y_userId_real_no_intenta_adquirir_el_cerrojo()
    {
        using var ambitoSiembra = _servicios.CreateScope();
        var usuario = await CrearUsuarioAsync(ambitoSiembra.ServiceProvider);

        // Token inventado: no es un token de Identity real para este usuario
        // (ni de otro), solo bytes cualesquiera codificados como espera el
        // parámetro `code` de la URL.
        var codigoInventado = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes("no-es-un-token-real"));

        var cerrojo = new CerrojoSiempreConcedidoFalso();
        using var ambito = _servicios.CreateScope();
        var pagina = CrearRestablecer(ambito.ServiceProvider, usuario.Id, codigoInventado, cerrojo);
        InvocarSync(pagina, "OnInitialized");
        await InvocarAsync(pagina, "OnInitializedAsync");
        RellenarEntrada(pagina, "Passw0rd!Nueva1");
        await InvocarAsync(pagina, "GuardarAsync");

        LeerCampo<bool>(pagina, "_enlaceInvalido").Should().BeTrue(
            "un token inventado tiene que caer en el mismo desenlace que un enlace inválido — sin distinguir " +
            "el motivo exacto, mismo criterio de no-enumeración que el resto de la página");
        LeerCampo<bool>(pagina, "_completado").Should().BeFalse();
        cerrojo.Invocaciones.Should().Be(0,
            "HUECO A: el token se rechaza en la prevalidación, ANTES de competir por el cerrojo — un token " +
            "inventado con un userId real no debe poder ocupar `credencial:{userId}` ni brevemente");
        _sesiones.CerradasTodas.Should().BeEmpty("un enlace rechazado no cambia la credencial ni revoca sesiones");
        _sesiones.DemasCerradas.Should().BeEmpty("la revocación previa exige el token ya prevalidado");
    }

    /// <summary>
    /// Intercalado real entre la prevalidación y el cerrojo: otra petición gasta el enlace mientras el
    /// contexto de esta tiene rastreada la cuenta con el sello antiguo. Solo la relectura en un ámbito
    /// propio lo ve; con la instancia rastreada el token seguiría verificando y se revocarían sesiones.
    /// </summary>
    [Fact]
    public async Task Restablecer_con_el_enlace_gastado_entre_la_prevalidacion_y_el_cerrojo_no_revoca_nada()
    {
        const string ContrasenaDeLaOtraPeticion = "Passw0rd!Primera1";

        using var ambitoSiembra = _servicios.CreateScope();
        var usuario = await CrearUsuarioAsync(ambitoSiembra.ServiceProvider);
        var token = await ambitoSiembra.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>()
            .GeneratePasswordResetTokenAsync(usuario);
        var codigo = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));

        var cerrojo = new CerrojoSiempreConcedidoFalso
        {
            AntesDeConceder = async () =>
            {
                using var otraPeticion = _servicios.CreateScope();
                var usuarios = otraPeticion.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var cuenta = await usuarios.FindByIdAsync(usuario.Id.ToString());
                (await usuarios.ResetPasswordAsync(cuenta!, token, ContrasenaDeLaOtraPeticion)).Succeeded.Should().BeTrue();
            },
        };
        using var ambito = _servicios.CreateScope();
        var pagina = CrearRestablecer(ambito.ServiceProvider, usuario.Id, codigo, cerrojo);
        InvocarSync(pagina, "OnInitialized");
        await InvocarAsync(pagina, "OnInitializedAsync");
        RellenarEntrada(pagina, "Passw0rd!Segunda2");
        await InvocarAsync(pagina, "GuardarAsync");

        LeerCampo<bool>(pagina, "_enlaceInvalido").Should().BeTrue();
        LeerCampo<bool>(pagina, "_completado").Should().BeFalse();
        _sesiones.DemasCerradas.Should().BeEmpty("con el enlace gastado no se revoca nada");
        _sesiones.CerradasTodas.Should().BeEmpty();

        using var ambitoVerificacion = _servicios.CreateScope();
        var verificacion = ambitoVerificacion.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        (await verificacion.CheckPasswordAsync((await verificacion.FindByIdAsync(usuario.Id.ToString()))!, ContrasenaDeLaOtraPeticion))
            .Should().BeTrue("la contraseña es la de la petición que gastó el enlace");
    }

    /// <summary>
    /// <c>ResetPasswordAsync</c> usa la instancia releída: una escritura ajena a la credencial entre la
    /// prevalidación y el cerrojo cambia el sello de concurrencia, y con la instancia rastreada de la
    /// petición el guardado fallaría tras haber revocado las sesiones.
    /// </summary>
    [Fact]
    public async Task Restablecer_con_una_escritura_ajena_antes_del_cerrojo_cambia_la_contrasena_con_la_cuenta_releida()
    {
        const string ContrasenaNueva = "Passw0rd!Nueva1";

        using var ambitoSiembra = _servicios.CreateScope();
        var usuario = await CrearUsuarioAsync(ambitoSiembra.ServiceProvider);
        var token = await ambitoSiembra.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>()
            .GeneratePasswordResetTokenAsync(usuario);
        var codigo = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));

        var cerrojo = new CerrojoSiempreConcedidoFalso
        {
            AntesDeConceder = async () =>
            {
                using var otraPeticion = _servicios.CreateScope();
                var usuarios = otraPeticion.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var cuenta = await usuarios.FindByIdAsync(usuario.Id.ToString());
                cuenta!.NombreCompleto = "Nombre cambiado por otra petición";
                (await usuarios.UpdateAsync(cuenta)).Succeeded.Should().BeTrue();
            },
        };
        using var ambito = _servicios.CreateScope();
        var pagina = CrearRestablecer(ambito.ServiceProvider, usuario.Id, codigo, cerrojo);
        InvocarSync(pagina, "OnInitialized");
        await InvocarAsync(pagina, "OnInitializedAsync");
        RellenarEntrada(pagina, ContrasenaNueva);
        await InvocarAsync(pagina, "GuardarAsync");

        LeerCampo<bool>(pagina, "_completado").Should().BeTrue();
        using var ambitoVerificacion = _servicios.CreateScope();
        var verificacion = ambitoVerificacion.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        (await verificacion.CheckPasswordAsync((await verificacion.FindByIdAsync(usuario.Id.ToString()))!, ContrasenaNueva))
            .Should().BeTrue();
    }

    /// <summary>
    /// Un restablecimiento termina entre la lectura de la página y el cerrojo. La cuenta de la página
    /// conserva el hash antiguo: sin mirar la base, <c>CheckPasswordAsync</c> aceptaría la contraseña
    /// antigua y se revocarían sesiones abiertas después del restablecimiento, con
    /// <c>ChangePasswordAsync</c> fallando luego por concurrencia. Con la contraseña errónea, tampoco se
    /// cuenta un fallo con esa misma copia.
    /// </summary>
    [Theory]
    [InlineData(ContrasenaAntigua)]
    [InlineData("Incorrecta#2026x")]
    public async Task Cambiar_con_un_restablecimiento_terminado_antes_del_cerrojo_no_verifica_ni_revoca(string contrasenaActual)
    {
        const string ContrasenaRestablecida = "Passw0rd!Restablecida1";

        using var ambitoSiembra = _servicios.CreateScope();
        var usuario = await CrearUsuarioConContrasenaAsync(ambitoSiembra.ServiceProvider);
        var token = await ambitoSiembra.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>()
            .GeneratePasswordResetTokenAsync(usuario);

        var cerrojo = new CerrojoSiempreConcedidoFalso
        {
            AntesDeConceder = async () =>
            {
                using var otraPeticion = _servicios.CreateScope();
                var usuarios = otraPeticion.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var cuenta = await usuarios.FindByIdAsync(usuario.Id.ToString());
                (await usuarios.ResetPasswordAsync(cuenta!, token, ContrasenaRestablecida)).Succeeded.Should().BeTrue();
            },
        };

        await CambiarYComprobarQueNoSeHaTocadoNadaAsync(usuario.Id, cerrojo, contrasenaActual, ContrasenaRestablecida);
    }

    /// <summary>
    /// Una escritura ajena a la credencial tampoco deja seguir: el sello de concurrencia ya no es el de la
    /// página y <c>ChangePasswordAsync</c> fallaría al guardar, con las sesiones ya revocadas.
    /// </summary>
    [Fact]
    public async Task Cambiar_con_una_escritura_ajena_antes_del_cerrojo_no_verifica_ni_revoca()
    {
        using var ambitoSiembra = _servicios.CreateScope();
        var usuario = await CrearUsuarioConContrasenaAsync(ambitoSiembra.ServiceProvider);

        var cerrojo = new CerrojoSiempreConcedidoFalso
        {
            AntesDeConceder = async () =>
            {
                using var otraPeticion = _servicios.CreateScope();
                var usuarios = otraPeticion.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var cuenta = await usuarios.FindByIdAsync(usuario.Id.ToString());
                cuenta!.NombreCompleto = "Nombre cambiado por otra petición";
                (await usuarios.UpdateAsync(cuenta)).Succeeded.Should().BeTrue();
            },
        };

        await CambiarYComprobarQueNoSeHaTocadoNadaAsync(usuario.Id, cerrojo, ContrasenaAntigua, ContrasenaAntigua);
    }

    private async Task CambiarYComprobarQueNoSeHaTocadoNadaAsync(
        Guid usuarioId, CerrojoSiempreConcedidoFalso cerrojo, string contrasenaActual, string contrasenaEsperada)
    {
        using var ambito = _servicios.CreateScope();
        var pagina = CrearCambiar(ambito.ServiceProvider, usuarioId, cerrojo);
        InvocarSync(pagina, "OnInitialized");
        RellenarEntradaCambio(pagina, contrasenaActual, "Nueva12345!Segura");
        await InvocarAsync(pagina, "CambiarContrasenaAsync");

        LeerCampo<string?>(pagina, "mensajeError").Should().Be(
            "Ya hay una operación sobre esta cuenta en curso. Espera un momento e inténtalo de nuevo.");
        _sesiones.DemasCerradas.Should().BeEmpty("la cuenta cambió mientras esta petición esperaba: no revoca nada");

        using var ambitoVerificacion = _servicios.CreateScope();
        var verificacion = ambitoVerificacion.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var guardada = (await verificacion.FindByIdAsync(usuarioId.ToString()))!;
        (await verificacion.CheckPasswordAsync(guardada, contrasenaEsperada)).Should().BeTrue();
        guardada.AccessFailedCount.Should().Be(0, "no se ha verificado nada contra lo que contar un fallo");
    }

    private const string ContrasenaAntigua = "Passw0rd!2024";

    private static async Task<ApplicationUser> CrearUsuarioConContrasenaAsync(IServiceProvider servicios)
    {
        var usuario = await CrearUsuarioAsync(servicios);
        (await servicios.GetRequiredService<UserManager<ApplicationUser>>().AddPasswordAsync(usuario, ContrasenaAntigua))
            .Succeeded.Should().BeTrue();
        return usuario;
    }

    private static async Task<ApplicationUser> CrearUsuarioAsync(IServiceProvider servicios)
    {
        var userManager = servicios.GetRequiredService<UserManager<ApplicationUser>>();
        var usuario = new ApplicationUser
        {
            UserName = $"{Guid.NewGuid():N}@x.test",
            Email = $"{Guid.NewGuid():N}@x.test",
            NombreCompleto = "Usuario de prueba",
            TenantId = Guid.NewGuid(),
            DebeCambiarContrasena = true,
        };
        (await userManager.CreateAsync(usuario)).Succeeded.Should().BeTrue();
        return usuario;
    }

    private RestablecerContrasena CrearRestablecer(
        IServiceProvider servicios, Guid userId, string codigo, CerrojoSiempreConcedidoFalso? cerrojo = null)
    {
        var usuarios = servicios.GetRequiredService<UserManager<ApplicationUser>>();
        var pagina = new RestablecerContrasena();
        EscribirPropiedad(pagina, "UserManager", usuarios);
        EscribirPropiedad(pagina, "SignInManager", new SignInManagerFalso(usuarios));
        EscribirPropiedad(pagina, "Ambitos", _servicios.GetRequiredService<IServiceScopeFactory>());
        EscribirPropiedad(pagina, "OpcionesIdentity", Opciones.Create(new IdentityOptions()));
        EscribirPropiedad(pagina, "LoggerFactory", NullLoggerFactory.Instance);
        EscribirPropiedad(pagina, "CerrojoCredencial", cerrojo ?? new CerrojoSiempreConcedidoFalso());
        EscribirPropiedad(pagina, "Seleccion", new SinSesionPrivilegiadaSeleccionada());
        EscribirPropiedad(pagina, "UserId", userId.ToString());
        EscribirPropiedad(pagina, "Code", codigo);
        return pagina;
    }

    private CambiarContrasena CrearCambiar(
        IServiceProvider servicios, Guid userId, CerrojoSiempreConcedidoFalso? cerrojo = null)
    {
        var usuarios = servicios.GetRequiredService<UserManager<ApplicationUser>>();
        var pagina = new CambiarContrasena();
        EscribirPropiedad(pagina, "UserManager", usuarios);
        EscribirPropiedad(pagina, "SignInManager", new SignInManagerFalso(usuarios));
        EscribirPropiedad(pagina, "Sesiones", _sesiones);
        EscribirPropiedad(pagina, "Ambitos", _servicios.GetRequiredService<IServiceScopeFactory>());
        EscribirPropiedad(pagina, "AuthenticationStateProvider", new AutenticacionFalsa(userId));
        EscribirPropiedad(pagina, "Navigation", new NavigationManagerFalsa());
        EscribirPropiedad(pagina, "OpcionesIdentity", Opciones.Create(new IdentityOptions()));
        EscribirPropiedad(pagina, "LoggerFactory", NullLoggerFactory.Instance);
        EscribirPropiedad(pagina, "CerrojoCredencial", cerrojo ?? new CerrojoSiempreConcedidoFalso());
        EscribirPropiedad(pagina, "Seleccion", new SinSesionPrivilegiadaSeleccionada());
        // Los textos reales del .resx: el mensaje uniforme de contraseña actual incorrecta sale de ahí (S-A-9).
        EscribirPropiedad(pagina, "Textos",
            new Microsoft.Extensions.Localization.StringLocalizer<CaeManager.Web.Components.Account.Recursos.TextosCuenta>(
                new Microsoft.Extensions.Localization.ResourceManagerStringLocalizerFactory(
                    Opciones.Create(new Microsoft.Extensions.Localization.LocalizationOptions()), NullLoggerFactory.Instance)));
        return pagina;
    }

    /// <summary>Rellena <c>Entrada</c> (ya creada por <c>OnInitialized</c>) antes de invocar el método bajo prueba.</summary>
    private static void RellenarEntrada(RestablecerContrasena pagina, string contrasenaNueva)
    {
        var entrada = LeerPropiedad(pagina, "Entrada")!;
        entrada.GetType().GetProperty("ContrasenaNueva")!.SetValue(entrada, contrasenaNueva);
        entrada.GetType().GetProperty("ConfirmarContrasenaNueva")!.SetValue(entrada, contrasenaNueva);
    }

    private static void RellenarEntradaCambio(CambiarContrasena pagina, string contrasenaActual, string contrasenaNueva)
    {
        var entrada = LeerPropiedad(pagina, "Entrada")!;
        entrada.GetType().GetProperty("ContrasenaActual")!.SetValue(entrada, contrasenaActual);
        entrada.GetType().GetProperty("ContrasenaNueva")!.SetValue(entrada, contrasenaNueva);
        entrada.GetType().GetProperty("ConfirmarContrasenaNueva")!.SetValue(entrada, contrasenaNueva);
    }

    // ── Reflexión: los métodos y campos bajo prueba son privados a propósito.
    // Invocarlos así ejercita el código de producción tal cual, sin bUnit y
    // sin necesitar un RenderHandle real — ninguno llama a StateHasChanged.
    // Mismo patrón que SelectorTemaGuardadoTrasEscrituraConcurrenteTests.

    private static void EscribirPropiedad(object instancia, string nombre, object? valor) =>
        (instancia.GetType().GetProperty(nombre, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"No se encontró la propiedad '{nombre}' en {instancia.GetType().Name}."))
            .SetValue(instancia, valor);

    private static object? LeerPropiedad(object instancia, string nombre) =>
        (instancia.GetType().GetProperty(nombre, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"No se encontró la propiedad '{nombre}' en {instancia.GetType().Name}."))
            .GetValue(instancia);

    private static T LeerCampo<T>(object instancia, string nombre) =>
        (T)(instancia.GetType().GetField(nombre, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"No se encontró el campo '{nombre}' en {instancia.GetType().Name}."))
            .GetValue(instancia)!;

    private static void InvocarSync(object instancia, string nombre)
    {
        var mi = instancia.GetType().GetMethod(nombre, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"No se encontró el método '{nombre}' en {instancia.GetType().Name}.");
        mi.Invoke(instancia, null);
    }

    private static async Task InvocarAsync(object instancia, string nombre)
    {
        var mi = instancia.GetType().GetMethod(nombre, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"No se encontró el método '{nombre}' en {instancia.GetType().Name}.");
        await (Task)mi.Invoke(instancia, null)!;
    }

    /// <summary>Anota la revocación que pide la página; ver el resumen de la clase para por qué no es la real.</summary>
    private sealed class SesionesAnotadas : IRegistroSesionesUsuario
    {
        public List<Guid> CerradasTodas { get; } = [];
        public List<Guid> DemasCerradas { get; } = [];

        public Task<int> CerrarTodasAsync(Guid usuarioId, CancellationToken ct = default)
        {
            CerradasTodas.Add(usuarioId);
            return Task.FromResult(1);
        }

        public Task<int> CerrarLasDemasAsync(Guid usuarioId, Guid? sidConservada, CancellationToken ct = default)
        {
            DemasCerradas.Add(usuarioId);
            return Task.FromResult(1);
        }

        public Task<bool> EstaVigenteAsync(Guid usuarioId, Guid sid, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RegistrarAsync(Guid usuarioId, Guid tenantPropietarioId, Guid sid, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> RevocarAsync(Guid usuarioId, Guid sid, CancellationToken ct = default) => throw new NotSupportedException();
    }

    // Las páginas construidas por reflexión no pasan por DI: la guarda de Sesión Privilegiada (ASVS V4.1.5) lee
    // Seleccion en cuanto se invoca el método, así que el arnés debe proporcionarla. Este doble representa el caso
    // normal, «sin Sesión Privilegiada seleccionada»; en producto [Inject] no admite null (DI falla si no está registrada).
    private sealed class SinSesionPrivilegiadaSeleccionada : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }

    private sealed class SinTenantActual : ITenantActual
    {
        public Guid? TenantId => null;
    }

    private sealed class AutenticacionFalsa(Guid usuarioId) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(
                new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, usuarioId.ToString())], "prueba"))));
    }

    private sealed class NavigationManagerFalsa : NavigationManager
    {
        public NavigationManagerFalsa() => Initialize("http://localhost/", "http://localhost/");

        protected override void NavigateToCore(string uri, NavigationOptions options)
        {
        }
    }

    /// <summary>
    /// Cerrojo de prueba que siempre concede: estas dos pruebas ejercitan
    /// ámbitos (scopes) SECUENCIALES, no concurrentes, así que el cerrojo real
    /// (Postgres, ya probado en <c>EleccionLiderPostgresServiceTests</c>) no
    /// aporta nada aquí — ejecuta el trabajo directamente.
    /// </summary>
    private sealed class CerrojoSiempreConcedidoFalso : IEleccionLiderService
    {
        /// <summary>
        /// Última clave recibida — permite comprobar que la página usa la
        /// clave compartida <c>credencial:{userId}</c>, y no otra (hallazgo
        /// de revisión, Codex: sin esto el test pasa igual con cualquier clave).
        /// </summary>
        public string? ClaveRecibida { get; private set; }

        /// <summary>Cuántas veces se intentó adquirir el cerrojo — HUECO A: debe quedarse en 0 ante un token inválido.</summary>
        public int Invocaciones { get; private set; }

        /// <summary>Lo que ocurre entre la prevalidación de la página y que obtenga el cerrojo.</summary>
        public Func<Task>? AntesDeConceder { get; init; }

        public async Task<bool> IntentarEjecutarComoLiderAsync(
            string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            ClaveRecibida = clave;
            Invocaciones++;
            if (AntesDeConceder is not null)
                await AntesDeConceder();
            await trabajo(cancellationToken);
            return true;
        }
    }

    /// <summary>
    /// Cuenta las rondas de <c>SaveChanges[Async]</c> que EF ejecuta con un
    /// <c>ApplicationUser</c> en estado <c>Modified</c> — HUECO B (revisión de
    /// #657): comprueba que la consolidación de <c>DebeCambiarContrasena</c>
    /// deja EXACTAMENTE una ronda por éxito, con las dos propiedades
    /// modificadas a la vez, no la contraseña en un <c>UpdateAsync</c> y la
    /// bandera en otro separado.
    ///
    /// <para>
    /// Mide en el nivel del <c>ChangeTracker</c> (qué propiedades EF decide
    /// persistir), no el SQL ejecutado — eso lo complementa
    /// <see cref="InterceptorConteoUpdatesRealesAspNetUsers"/> más abajo, que sí
    /// cuenta el <c>UPDATE</c> físico. Esta clase demuestra la mitad
    /// "qué se decidió guardar"; la otra, "qué se ejecutó de verdad" — hacen
    /// falta las dos para que la consolidación quede probada de extremo a
    /// extremo.
    /// </para>
    ///
    /// Solo cuenta a partir de <see cref="Reiniciar"/>: <c>InitializeAsync</c>
    /// también dispara guardados (migraciones, siembra) que no son los que
    /// este contrato mide.
    /// </summary>
    private sealed class InterceptorConteoGuardadosAspNetUsers : SaveChangesInterceptor
    {
        private readonly List<RondaGuardado> _rondas = [];

        public IReadOnlyList<RondaGuardado> Rondas => _rondas;

        public void Reiniciar() => _rondas.Clear();

        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
            Registrar(eventData.Context);
            return base.SavingChanges(eventData, result);
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Registrar(eventData.Context);
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }

        private void Registrar(DbContext? contexto)
        {
            if (contexto is null) return;
            foreach (var entrada in contexto.ChangeTracker.Entries<ApplicationUser>())
            {
                if (entrada.State != EntityState.Modified) continue;
                _rondas.Add(new RondaGuardado(
                    entrada.Property(nameof(ApplicationUser.PasswordHash)).IsModified,
                    entrada.Property(nameof(ApplicationUser.DebeCambiarContrasena)).IsModified));
            }
        }
    }

    private sealed record RondaGuardado(bool PasswordHashModificado, bool DebeCambiarContrasenaModificado);

    /// <summary>
    /// Cuenta los <c>UPDATE "AspNetUsers"</c> que Postgres ejecuta de verdad —
    /// el complemento de <see cref="InterceptorConteoGuardadosAspNetUsers"/>
    /// que faltaba (hallazgo de Codex al revisar este incremento): el
    /// <c>ChangeTracker</c> demuestra qué se decidió guardar, no que la
    /// escritura física ocurriera una sola vez.
    ///
    /// <para>
    /// Engancha en <c>ReaderExecuted[Async]</c>, no en
    /// <c>NonQueryExecuting[Async]</c>: Npgsql EF Core 10.0.3 no usa
    /// <c>DbBatch</c> para este flujo — <c>NpgsqlModificationCommandBatch</c>
    /// hereda de <c>ReaderModificationCommandBatch</c> y ejecuta el lote de
    /// modificación con <c>ExecuteReaderAsync</c>, no con
    /// <c>ExecuteNonQueryAsync</c>. Un interceptor enganchado en
    /// <c>NonQueryExecuting[Async]</c> (probado primero) capturaba 0 comandos
    /// con una escritura real ejecutándose — no porque EF batchee distinto,
    /// sino porque ese era el callback equivocado para este proveedor.
    /// </para>
    ///
    /// Solo cuenta a partir de <see cref="Reiniciar"/>, mismo motivo que
    /// <see cref="InterceptorConteoGuardadosAspNetUsers"/>.
    /// </summary>
    private sealed class InterceptorConteoUpdatesRealesAspNetUsers : DbCommandInterceptor
    {
        private int _conteo;

        public int Conteo => _conteo;

        public void Reiniciar() => _conteo = 0;

        public override DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData eventData, DbDataReader result)
        {
            Registrar(command);
            return base.ReaderExecuted(command, eventData, result);
        }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            Registrar(command);
            return base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
        }

        private void Registrar(DbCommand command)
        {
            if (command.CommandText.Contains("UPDATE \"AspNetUsers\"", StringComparison.Ordinal))
            {
                _conteo++;
            }
        }
    }

    /// <summary>
    /// <see cref="SignInManager{TUser}"/> es una clase concreta; solo se
    /// sustituyen <c>SignOutAsync</c> y <c>RefreshSignInAsync</c>, que en
    /// producción necesitan un <see cref="HttpContext"/> real para
    /// reemitir/borrar la cookie — aquí basta con saber si se llamaron.
    /// </summary>
    private sealed class SignInManagerFalso(UserManager<ApplicationUser> usuarios) : SignInManager<ApplicationUser>(
        usuarios, new HttpContextAccessor(),
        new UserClaimsPrincipalFactory<ApplicationUser>(usuarios, Opciones.Create(new IdentityOptions())),
        Opciones.Create(new IdentityOptions()), NullLogger<SignInManager<ApplicationUser>>.Instance,
        new AuthenticationSchemeProvider(Opciones.Create(new AuthenticationOptions())),
        new DefaultUserConfirmation<ApplicationUser>())
    {
        public bool SesionCerrada { get; private set; }
        public bool SesionReemitida { get; private set; }

        public override Task SignOutAsync()
        {
            SesionCerrada = true;
            return Task.CompletedTask;
        }

        public override Task RefreshSignInAsync(ApplicationUser user)
        {
            SesionReemitida = true;
            return Task.CompletedTask;
        }
    }
}
