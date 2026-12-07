using System.ComponentModel.DataAnnotations;
using System.Text;
using CaeManager.Application.Common;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.Account;
using CaeManager.Web.Components.Account.Recursos;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Components.Account.Pages;

public partial class RestablecerContrasena : ComponentBase
{
    private const string NombreFormulario = "restablecer-contrasena";

    [Inject] private UserManager<ApplicationUser> UserManager { get; set; } = default!;
    [Inject] private SignInManager<ApplicationUser> SignInManager { get; set; } = default!;
    [Inject] private IServiceScopeFactory Ambitos { get; set; } = default!;
    [Inject] private IOptions<IdentityOptions> OpcionesIdentity { get; set; } = default!;
    [Inject] private NavigationManager Navigation { get; set; } = default!;
    [Inject] private ILoggerFactory LoggerFactory { get; set; } = default!;
    [Inject] private IEleccionLiderService CerrojoCredencial { get; set; } = default!;
    [Inject] private IClienteActivoSeleccionado Seleccion { get; set; } = default!;
    [Inject] private IStringLocalizer<TextosCuenta> Textos { get; set; } = default!;

    [SupplyParameterFromQuery(Name = "userId")]
    private string? UserId { get; set; }

    [SupplyParameterFromQuery(Name = "code")]
    private string? Code { get; set; }

    [SupplyParameterFromForm]
    private DatosEntrada? Entrada { get; set; }

    [CascadingParameter] private HttpContext? HttpContext { get; set; }

    private bool EsPost => HttpContext is { } contexto && HttpMethods.IsPost(contexto.Request.Method);

    private ApplicationUser? _usuario;
    private string? _token;
    private bool _enlaceInvalido;
    private bool _completado;
    private string? _mensajeError;
    private string? ExplicacionCuenta => _usuario?.Email is { } correo ? $"Para la cuenta {correo}." : null;

    // Aquí vivía PuedeGuardar, que gobernaba el disabled del botón. Retirado
    // en vez de dejarlo sin uso: era una barrera que NUNCA llegaba a
    // evaluarse con datos —esta página es SSR estática y solo se renderiza una
    // vez, con la contraseña vacía—, así que el botón nacía deshabilitado y
    // nada podía habilitarlo. Dejar la propiedad ahí invitaría a volver a
    // cablearla al botón y reintroducir el mismo bloqueo.
    //
    // Lo que sí comprobaba —que las dos contraseñas coincidan— está ahora en
    // GuardarAsync, que es donde corre de verdad. Y la política la aplica el
    // propio GuardarAsync antes de revocar sesiones, y otra vez
    // ResetPasswordAsync al cambiar la contraseña.
    //
    // Los requisitos se anuncian con RequisitosContrasena, que los marca en
    // vivo desde el navegador; la coincidencia también se anuncia en vivo.

    protected override void OnInitialized() => Entrada ??= new DatosEntrada();

    protected override async Task OnInitializedAsync()
    {
        if (DenegarSesionPrivilegiada()) return;
        if (!Guid.TryParse(UserId, out var usuarioId) || string.IsNullOrWhiteSpace(Code))
        {
            _enlaceInvalido = true;
            return;
        }

        string token;
        try
        {
            token = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(Code));
        }
        catch (FormatException)
        {
            _enlaceInvalido = true;
            return;
        }

        // Antes de que exista Tenant, la búsqueda por Id bajo la RLS de AspNetUsers (P1-M1)
        // permite verificar el token. Solo un token válido para una cuenta encontrada permite mostrar su correo.
        using var identificacion = AmbitoIdentificacionSinTenant.Abrir();
        var usuario = await UserManager.FindByIdAsync(usuarioId.ToString());
        // La cuenta ficticia solo se usa en memoria para ejecutar la misma verificación de Identity. Iguala el
        // trabajo de la verificación, no el de la búsqueda: FindByIdAsync hace un viaje más a la base cuando la
        // cuenta existe. Aceptado: solo revelaría que un Guid de 122 bits es una cuenta, sin correo ni Tenant.
        var tokenValido = await TokenDeRestablecimientoValidoAsync(
            usuario ?? new ApplicationUser { Id = usuarioId, SecurityStamp = string.Empty }, token);
        if (usuario is null || !tokenValido)
        {
            if (EsPost)
                RegistrarTokenNoValido(usuarioId);

            _enlaceInvalido = true;
            return;
        }

        _usuario = usuario;
        _token = token;
    }

    private Task<bool> TokenDeRestablecimientoValidoAsync(ApplicationUser usuario, string token) =>
        UserManager.VerifyUserTokenAsync(
            usuario, UserManager.Options.Tokens.PasswordResetTokenProvider,
            UserManager<ApplicationUser>.ResetPasswordTokenPurpose, token);

    // El Id es el de la URL en las dos ramas (cuenta existente o no): el registro es idéntico y atribuible.
    private void RegistrarTokenNoValido(Guid usuarioId) =>
        LoggerFactory.CreateLogger(AuditoriaAutenticacion.CategoriaLog).LogWarning(
            "Restablecimiento de contraseña rechazado (token inválido o caducado, prevalidación): {UsuarioId}", usuarioId);

    // Coherencia con el rol de solo lectura que TenantRlsConnectionInterceptor adopta con esta misma coordenada:
    // la guarda da un mensaje y un aviso en vez del fallo de Postgres (ASVS 4.0.3 V4.1.5). Solo actúa con la sesión
    // iniciada y la selección viva: sin sesión, o con una selección caducada, retirada o de otro usuario, es null.
    private bool DenegarSesionPrivilegiada()
    {
        if (Seleccion.SesionPrivilegiadaIdSeleccionada is { } sesionId)
        {
            LoggerFactory.CreateLogger(AuditoriaAutenticacion.CategoriaLog).LogWarning(
                "Restablecimiento de contraseña denegado durante la Sesión Privilegiada {SesionPrivilegiadaId}.", sesionId);
            _mensajeError = Textos["SesionPrivilegiadaRestablecerContrasena"];
            return true;
        }
        return false;
    }

    private async Task GuardarAsync()
    {
        if (DenegarSesionPrivilegiada()) return;
        if (_usuario is null || _token is null || Entrada is null) return;

        // Antes de que exista Tenant: la cuenta se busca por su clave bajo la RLS
        // de AspNetUsers (ver AmbitoIdentificacionSinTenant, P1-M1).
        using var identificacion = AmbitoIdentificacionSinTenant.Abrir();

        // La coincidencia se comprueba AQUÍ, no en el disabled del botón.
        //
        // Antes la única barrera era `PuedeGuardar`, y no funcionaba: esta
        // página es SSR estática, así que ese disabled se evaluaba una sola vez
        // en servidor con la contraseña vacía y el botón nacía deshabilitado
        // para siempre. Al quitarlo hay que poner la comprobación donde sí
        // corre, o `ResetPasswordAsync` establecería `ContrasenaNueva`
        // ignorando en silencio el campo de confirmación — y el usuario se
        // quedaría con una contraseña distinta de la que creyó escribir dos
        // veces, sin ningún aviso. `DatosEntrada` no lleva `[Compare]`, así que
        // el validador de anotaciones tampoco lo cubre.
        //
        // Mismo sitio y mismo patrón que CambiarContrasena.razor.
        if (Entrada.ContrasenaNueva != Entrada.ConfirmarContrasenaNueva)
        {
            _mensajeError = "La confirmación no coincide con la contraseña nueva.";
            return;
        }

        _mensajeError = null;

        // El enlace puede caducar tras inicializar la página. Se vuelve a validar antes de
        // competir por el cerrojo. Dentro del cerrojo se comprueba con la cuenta releída
        // antes de revocar sesiones, y ResetPasswordAsync vuelve a comprobarlo al cambiar la contraseña.
        if (!await TokenDeRestablecimientoValidoAsync(_usuario, _token))
        {
            RegistrarTokenNoValido(_usuario.Id);
            _enlaceInvalido = true;
            return;
        }

        var logger = LoggerFactory.CreateLogger(AuditoriaAutenticacion.CategoriaLog);

        // Prevalidación de la política, por lo mismo que la del token: una
        // contraseña que Identity va a rechazar no cierra ninguna sesión. Son
        // los validadores que ResetPasswordAsync aplica por dentro, en el mismo
        // orden respecto al token, con el mismo mensaje.
        var incumplidos = await ValidacionContrasena.IncumplidosAsync(UserManager, _usuario, Entrada.ContrasenaNueva);
        if (incumplidos.Count > 0)
        {
            _mensajeError = string.Join(" ", incumplidos.Select(e => e.Description));
            return;
        }

        // Cerrojo no bloqueante compartido con CambiarContrasena.razor bajo la
        // misma clave `credencial:{userId}` — las dos pantallas mutan la
        // misma credencial de Identity, así que un restablecimiento y un
        // cambio autenticado que coincidan en el tiempo para el mismo usuario
        // también deben excluirse entre sí, no solo dos restablecimientos
        // entre sí. NO comparte clave con `verificar-2fa:{userId}` (cerrojo
        // distinto, en LoginCon2fa): son operaciones distintas y no hay
        // motivo para que una bloquee a la otra.
        //
        // Se adquiere DESPUÉS de volver a validar el token y ANTES de tocar ResetPasswordAsync: el
        // competidor se rechaza sin gastar ningún intento contra Identity.
        //
        // En un ámbito de servicios propio: _usuario se leyó antes del cerrojo y el contexto de la petición
        // lo tiene rastreado (ver AmbitoDeCredencial).
        IdentityResult? resultadoObtenido = null;
        var enlaceGastado = false;
        await using var credencial = AmbitoDeCredencial.Abrir(Ambitos);
        var ejecutado = await CerrojoCredencial.IntentarEjecutarComoLiderAsync(
            $"credencial:{_usuario.Id}",
            async _ =>
            {
                // Lo primero, antes de revocar: otro restablecimiento pudo gastar el enlace entre la
                // prevalidación y el cerrojo, y con un enlace gastado no se revoca nada.
                var cuenta = await credencial.ReleerSiElEnlaceValeAsync(_usuario.Id, _token);
                if (cuenta is null)
                {
                    enlaceGastado = true;
                    return;
                }

                // ASVS 4.0.3 V3.3.3. Las filas de sesión se revocan ANTES de cambiar la credencial: la
                // revocación y Identity van por caminos distintos, sin transacción común, y al revés un
                // fallo aquí dejaría la contraseña cambiada, el enlace gastado y las sesiones vivas; una
                // cookie aún sin revalidar podría salir de RefreshSignInAsync con el sello nuevo. Así, si
                // falla, se propaga sin haber cambiado nada y este enlace sigue valiendo para reintentar.
                // Si lo que falla es ResetPasswordAsync, la cuenta queda sin sesiones y con su contraseña,
                // el lado seguro. CerrarLasDemasAsync porque no rota el sello: el token depende de él, y
                // CerrarTodasAsync lo invalidaría antes de usarlo. Sin sesión conservada, revoca todas.
                await credencial.Sesiones.CerrarLasDemasAsync(cuenta.Id, null);

                // Se fija ANTES de ResetPasswordAsync, sobre la misma
                // instancia de la cuenta que la operación va a actualizar:
                // así Identity persiste el fin del cambio obligatorio en la
                // MISMA actualización que la contraseña, sin un UpdateAsync
                // posterior separado. Ese segundo UpdateAsync era el estado
                // parcial: si fallaba, la contraseña ya había cambiado pero
                // DebeCambiarContrasena seguía en true. Si ResetPasswordAsync
                // falla (token inválido, política de contraseña), no se
                // persiste en base de datos ni la contraseña ni esta bandera
                // — porque Identity no llega a guardar.
                cuenta.DebeCambiarContrasena = false;
                resultadoObtenido = await credencial.RestablecerAsync(cuenta, _token, Entrada.ContrasenaNueva);
                if (!resultadoObtenido.Succeeded)
                    return;

                logger.LogInformation("Restablecimiento de contraseña correcto: {UsuarioId}", cuenta.Id);

                // ASVS 4.0.3 V3.3.3. Segunda pasada, tras la previa y aún dentro del cerrojo: rota el sello, y
                // fuera de él esa escritura se cruzaría con un cambio de contraseña concurrente. Se lleva lo que
                // se haya abierto con la contraseña antigua entre las dos. Rotar el sello no basta: durante el
                // intervalo de revalidación, una cookie de esa sesión podría llegar a RefreshSignInAsync (alta de
                // TOTP) y salir con el sello nuevo. Un fallo se propaga, como en CierreSesionEnServidor: la página
                // no dice «actualizada» con sesiones abiertas. La contraseña ya cambió y este enlace ya no vuelve
                // a servir, pero solo quedan sin revocar las de esa ventana, hasta otro restablecimiento con un
                // enlace nuevo.
                await credencial.Sesiones.CerrarTodasAsync(cuenta.Id);
            },
            CancellationToken.None);

        if (!ejecutado)
        {
            logger.LogWarning(
                "Restablecimiento de contraseña rechazado, ya había una operación de credencial en curso: {UsuarioId}",
                _usuario.Id);
            _mensajeError = "Ya hay una operación sobre esta cuenta en curso. Espera un momento e inténtalo de nuevo.";
            return;
        }

        if (enlaceGastado)
        {
            logger.LogWarning("Restablecimiento de contraseña rechazado (enlace gastado antes del cerrojo): {UsuarioId}", _usuario.Id);
            _enlaceInvalido = true;
            return;
        }

        // ejecutado == true garantiza que el delegado corrió y asignó el resultado.
        var resultado = resultadoObtenido!;

        if (!resultado.Succeeded)
        {
            // Un token caducado o ya usado cae aquí igual que un fallo de
            // política de contraseña — no se distingue el motivo exacto
            // en el mensaje (mismo criterio de no-enumeración que
            // Login.razor), pero si el problema es el token se ofrece
            // directamente pedir uno nuevo.
            if (resultado.Errors.Any(e => e.Code is "InvalidToken"))
            {
                logger.LogWarning("Restablecimiento de contraseña rechazado (token inválido o caducado): {UsuarioId}", _usuario.Id);
                _enlaceInvalido = true;
                return;
            }

            _mensajeError = string.Join(" ", resultado.Errors.Select(e => e.Description));
            return;
        }

        await SignInManager.SignOutAsync();
        _completado = true;
    }

    private sealed class DatosEntrada
    {
        [Required(ErrorMessage = "Introduce la contraseña nueva.")]
        public string ContrasenaNueva { get; set; } = string.Empty;

        [Required(ErrorMessage = "Confirma la contraseña nueva.")]
        public string ConfirmarContrasenaNueva { get; set; } = string.Empty;
    }
}
