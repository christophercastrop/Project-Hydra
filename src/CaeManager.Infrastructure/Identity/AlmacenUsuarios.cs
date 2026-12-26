using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using CaeManager.Application.Common;
using CaeManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Infrastructure.Identity;

/// <summary>
/// El almacén de usuarios de Identity con una sola diferencia: los códigos de
/// recuperación de la verificación en dos pasos se guardan con hash, no en claro
/// (P0-8 del plan de madurez 09-24, hallazgo FS-01).
///
/// <para>
/// <b>Por qué hace falta.</b> El <c>UserStoreBase</c> de ASP.NET Core Identity
/// guarda los códigos tal cual, unidos por <c>;</c>, en la fila
/// <c>[AspNetUserStore]/RecoveryCodes</c> de <c>AspNetUserTokens</c>. Un código de
/// recuperación sustituye a la aplicación autenticadora: quien lea esa fila
/// (una copia de seguridad, un volcado, una consulta con el rol de mantenimiento)
/// tendría el segundo factor de cualquier cuenta. La auditoría ya enmascara el
/// valor (<c>AuditoriaInterceptor.PropiedadesSensiblesPorTipo</c>), pero eso cubre
/// el historial, no la fila viva.
/// </para>
///
/// <para>
/// <b>Qué cambia.</b> Solo los tres métodos de <c>IUserTwoFactorRecoveryCodeStore</c>.
/// <c>UserManager.GenerateNewTwoFactorRecoveryCodesAsync</c> genera los códigos y
/// se los devuelve al llamante una sola vez; aquí llegan en claro y se guardan
/// como PBKDF2 con sal propia por código. Canjear uno lo compara con cada hash y
/// lo quita de la lista: sirve una sola vez. La fila sigue en la misma tabla y
/// con el mismo nombre, así que el enmascarado de la auditoría y el borrado al
/// restablecer (<c>RemoveAuthenticationTokenAsync</c>) siguen valiendo igual.
/// </para>
///
/// <para>
/// Una fila con el formato antiguo (en claro) no se acepta: no se contó ningún
/// código de recuperación antes de este almacén (FS-01 midió cero usos de
/// <c>GenerateNewTwoFactorRecoveryCodesAsync</c> en <c>src</c>), y aceptar el
/// formato en claro sería mantener viva justo la debilidad que esto cierra.
/// </para>
///
/// <para>
/// <b>Cuentas antes de que exista Tenant (P1-M1).</b> <c>AspNetUsers</c> tiene RLS
/// por Tenant (migración <c>RlsAspNetUsers</c>): sin Tenant en el contexto no se ve
/// ninguna fila. Dentro de <see cref="AmbitoIdentificacionSinTenant"/>, y solo
/// mientras <see cref="ITenantActual"/> no tenga Tenant, las búsquedas por clave
/// (Id, nombre, correo) resuelven primero el Tenant de la cuenta con una función
/// <c>SECURITY DEFINER</c> de la que solo se lee ese dato, y leen la fila dentro de
/// <see cref="AmbitoTenantExplicito"/>: bajo la política de su propio Tenant, igual
/// que <c>ApiKeyAuthenticationHandler</c> con <c>app_tenant_de_clave_api</c>. Los roles
/// de la cuenta (<c>GetRolesAsync</c>; no <c>IsInRoleAsync</c> ni <c>GetUsersInRoleAsync</c>),
/// sus claims (<c>GetClaimsAsync</c>), sus accesos externos (<c>GetLoginsAsync</c>) y sus tokens
/// (<c>FindTokenAsync</c>) se leen en ese mismo ámbito; quitar un acceso externo y quitar o cambiar
/// un claim no pasan por aquí, y ningún camino de identificación los usa. <c>FindByLoginAsync</c>
/// identifica la cuenta a partir del vínculo. Las escrituras de esos caminos (el contador de intentos
/// fallidos, el restablecimiento de la contraseña, el vínculo de la identidad de Microsoft) corren en
/// el Tenant de la cuenta que se escribe. Fuera de ese ámbito, o con Tenant, el almacén se comporta
/// como el de Identity y la política decide.
/// </para>
/// </summary>
public class AlmacenUsuarios(
    CaeManagerDbContext context, ITenantActual tenantActual, IdentityErrorDescriber? describer = null,
    ISelloSeguridadCuenta? sellos = null)
    : UserStore<ApplicationUser, IdentityRole<Guid>, CaeManagerDbContext, Guid>(context, describer)
{
    /// <summary>
    /// Toda rotación del sello de Identity pasa por aquí con el sello anterior aún en la entidad: lo
    /// necesita el refresco de la cookie de esta petición (ver <see cref="SelloSeguridadCuenta"/>). Sin
    /// la anotación, ese refresco falla en cerrado.
    /// </summary>
    public override Task SetSecurityStampAsync(ApplicationUser user, string stamp, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        sellos?.AnotarRotacion(user.Id, user.SecurityStamp);
        return base.SetSecurityStampAsync(user, stamp, cancellationToken);
    }

    // Los mismos valores que las constantes privadas de UserStoreBase: la fila
    // es la misma que usaría Identity sin este almacén.
    internal const string ProveedorInterno = "[AspNetUserStore]";
    internal const string NombreTokenCodigosRecuperacion = "RecoveryCodes";

    private const string PrefijoFormato = "pbkdf2-sha256$";
    private const int Iteraciones = 100_000;
    private const int BytesSal = 16;
    private const int BytesHash = 32;

    // ── Cuentas antes de que exista Tenant (P1-M1) ─────────────────────────

    private bool ResuelveSinTenant => IdentificaSinTenant(tenantActual);

    private static bool IdentificaSinTenant(ITenantActual tenantActual) =>
        tenantActual.TenantId is null && AmbitoIdentificacionSinTenant.Abierto;

    public override async Task<ApplicationUser?> FindByIdAsync(string userId, CancellationToken cancellationToken = default)
    {
        if (!ResuelveSinTenant || !Guid.TryParse(userId, out var id))
            return await base.FindByIdAsync(userId, cancellationToken);

        return await EnTenantAsync(await ResolverTenantPorIdAsync(id, cancellationToken),
            () => base.FindByIdAsync(userId, cancellationToken));
    }

    protected override async Task<ApplicationUser?> FindUserAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (!ResuelveSinTenant)
            return await base.FindUserAsync(userId, cancellationToken);

        return await EnTenantAsync(await ResolverTenantPorIdAsync(userId, cancellationToken),
            () => base.FindUserAsync(userId, cancellationToken));
    }

    public override async Task<ApplicationUser?> FindByNameAsync(
        string normalizedUserName, CancellationToken cancellationToken = default)
    {
        if (!ResuelveSinTenant)
            return await base.FindByNameAsync(normalizedUserName, cancellationToken);

        var tenants = await TenantsPorNombreNormalizadoAsync(Context, normalizedUserName, cancellationToken);
        return await EnTenantAsync(TenantUnico(tenants),
            () => base.FindByNameAsync(normalizedUserName, cancellationToken));
    }

    public override async Task<ApplicationUser?> FindByEmailAsync(
        string normalizedEmail, CancellationToken cancellationToken = default)
    {
        if (!ResuelveSinTenant)
            return await base.FindByEmailAsync(normalizedEmail, cancellationToken);

        var tenants = await TenantsPorEmailNormalizadoAsync(Context, normalizedEmail, cancellationToken);
        return await EnTenantAsync(TenantUnico(tenants),
            () => base.FindByEmailAsync(normalizedEmail, cancellationToken));
    }

    public override Task<IList<string>> GetRolesAsync(ApplicationUser user, CancellationToken cancellationToken = default) =>
        EnTenantDeLaCuentaAsync(user, () => base.GetRolesAsync(user, cancellationToken));

    public override Task<IList<Claim>> GetClaimsAsync(ApplicationUser user, CancellationToken cancellationToken = default) =>
        EnTenantDeLaCuentaAsync(user, () => base.GetClaimsAsync(user, cancellationToken));

    public override Task<IList<UserLoginInfo>> GetLoginsAsync(ApplicationUser user, CancellationToken cancellationToken = default) =>
        EnTenantDeLaCuentaAsync(user, () => base.GetLoginsAsync(user, cancellationToken));

    // Toda lectura de un token pasa por aquí (la clave TOTP, los códigos de recuperación), también la que
    // precede a guardarlo o a borrarlo.
    protected override Task<IdentityUserToken<Guid>?> FindTokenAsync(
        ApplicationUser user, string loginProvider, string name, CancellationToken cancellationToken) =>
        EnTenantDeLaCuentaAsync(user, () => base.FindTokenAsync(user, loginProvider, name, cancellationToken));

    public override Task<IdentityResult> CreateAsync(ApplicationUser user, CancellationToken cancellationToken = default) =>
        EnTenantDeLaCuentaAsync(user, () => base.CreateAsync(user, cancellationToken));

    public override Task<IdentityResult> UpdateAsync(ApplicationUser user, CancellationToken cancellationToken = default) =>
        EnTenantDeLaCuentaAsync(user, () => base.UpdateAsync(user, cancellationToken));

    public override Task<IdentityResult> DeleteAsync(ApplicationUser user, CancellationToken cancellationToken = default) =>
        EnTenantDeLaCuentaAsync(user, () => base.DeleteAsync(user, cancellationToken));

    /// <summary>
    /// Una cuenta que un camino sin Tenant ya tiene delante (la cargó por su clave
    /// dentro del mismo ámbito, o le está vinculando el SSO su identidad) se escribe, y sus
    /// roles, claims, accesos externos y tokens se leen, en su propio Tenant. Con Tenant en el
    /// contexto, o fuera del ámbito, decide la política con el contexto que haya.
    /// </summary>
    private Task<T> EnTenantDeLaCuentaAsync<T>(ApplicationUser user, Func<Task<T>> operar) =>
        EnTenantDeLaCuentaAsync(tenantActual, user, operar);

    /// <summary>La misma regla para <see cref="RegistroUltimoPasoTotpPostgres"/>, que escribe un token sin pasar por el almacén.</summary>
    internal static async Task<T> EnTenantDeLaCuentaAsync<T>(ITenantActual tenantActual, ApplicationUser user, Func<Task<T>> operar)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (!IdentificaSinTenant(tenantActual) || user.TenantId == Guid.Empty) return await operar();

        using (AmbitoTenantExplicito.Establecer(user.TenantId))
            return await operar();
    }

    private static async Task<ApplicationUser?> EnTenantAsync(Guid? tenantId, Func<Task<ApplicationUser?>> leer)
    {
        if (tenantId is not { } tenant) return null;

        using (AmbitoTenantExplicito.Establecer(tenant))
            return await leer();
    }

    /// <summary>
    /// El índice de <c>NormalizedEmail</c> no es único: dos cuentas con el mismo correo
    /// en Tenants distintos harían que la búsqueda de Identity fallara igual
    /// (<c>SingleOrDefault</c>). Se falla aquí, antes de elegir un Tenant al azar.
    /// </summary>
    private static Guid? TenantUnico(IReadOnlyList<Guid> tenants)
    {
        var distintos = tenants.Distinct().ToList();
        return distintos.Count switch
        {
            0 => null,
            1 => distintos[0],
            _ => throw new InvalidOperationException(
                "Hay más de una cuenta con esa clave en Tenants distintos; la búsqueda sin Tenant no puede elegir."),
        };
    }

    private Task<Guid?> ResolverTenantPorIdAsync(Guid id, CancellationToken cancellationToken) =>
        TenantDeCuentaAsync(Context, id, cancellationToken);

    // Las funciones SECURITY DEFINER sobre AspNetUsers. Estáticas e internas: las
    // usan también ValidadorUnicidadGlobalCuenta y ClaveApiRepository (estado de la cuenta que
    // emitió una clave de API), y ProhibicionSqlCrudoYFiltrosIgnoradosTests congela estas
    // líneas como los únicos sitios que las invocan. Exigen el contexto RLS firmado (migraciones
    // OraculosTransversalesExigenContextoFirmado y ResolucionesRestantesExigenContextoFirmado): el
    // interceptor lo pone en toda conexión, y quien solo tiene la credencial de cae_app_runtime no
    // puede firmarlo.

    internal static Task<Guid?> TenantDeCuentaAsync(CaeManagerDbContext db, Guid cuentaId, CancellationToken cancellationToken) =>
        db.Database.SqlQuery<Guid?>($"SELECT app_tenant_de_cuenta({cuentaId}) AS \"Value\"")
            .SingleAsync(cancellationToken);

    /// <summary>
    /// Los dos datos de la cuenta que deciden si respalda una clave de API
    /// (<see cref="ApplicationUser.AdmiteClaveEmitidaEn"/>), o <c>null</c> si la cuenta no existe.
    /// Función SECURITY DEFINER porque la cuenta es de otro Tenant que el de la clave
    /// (migración CuentaEmisoraCortaClaveApi).
    /// </summary>
    internal static async Task<EstadoCuentaEmisora?> EstadoCuentaEmisoraAsync(CaeManagerDbContext db, Guid cuentaId, CancellationToken cancellationToken) =>
        (await db.Database.SqlQuery<EstadoCuentaEmisora>(
                $"SELECT fin_bloqueo AS \"FinBloqueo\", claves_validas_desde AS \"ClavesApiValidasDesdeUtc\" FROM app_estado_cuenta_emisora({cuentaId})")
            .ToListAsync(cancellationToken))
        .SingleOrDefault();

    private static async Task<IReadOnlyList<Guid>> TenantsPorNombreNormalizadoAsync(
        CaeManagerDbContext db, string nombreNormalizado, CancellationToken cancellationToken) =>
        await db.Database.SqlQuery<Guid>(
                $"SELECT tenant_id AS \"Value\" FROM app_cuenta_por_nombre_normalizado({nombreNormalizado})")
            .ToListAsync(cancellationToken);

    private static async Task<IReadOnlyList<Guid>> TenantsPorEmailNormalizadoAsync(
        CaeManagerDbContext db, string emailNormalizado, CancellationToken cancellationToken) =>
        await db.Database.SqlQuery<Guid>(
                $"SELECT tenant_id AS \"Value\" FROM app_cuentas_por_email_normalizado({emailNormalizado})")
            .ToListAsync(cancellationToken);

    /// <summary>
    /// La unicidad global (<see cref="ValidadorUnicidadGlobalCuenta"/>) solo necesita saber si otra
    /// cuenta usa ese valor: quien da de alta una cuenta no recibe el Id ni el Tenant de la otra.
    /// </summary>
    internal static Task<bool> NombreEnUsoPorOtraCuentaAsync(
        CaeManagerDbContext db, string nombreNormalizado, Guid cuentaId, CancellationToken cancellationToken) =>
        db.Database.SqlQuery<bool>($"SELECT app_nombre_en_uso_por_otra_cuenta({nombreNormalizado}, {cuentaId}) AS \"Value\"")
            .SingleAsync(cancellationToken);

    internal static Task<bool> CorreoEnUsoPorOtraCuentaAsync(
        CaeManagerDbContext db, string emailNormalizado, Guid cuentaId, CancellationToken cancellationToken) =>
        db.Database.SqlQuery<bool>($"SELECT app_correo_en_uso_por_otra_cuenta({emailNormalizado}, {cuentaId}) AS \"Value\"")
            .SingleAsync(cancellationToken);

    // ── Códigos de recuperación de la 2FA (P0-8) ───────────────────────────

    public override Task ReplaceCodesAsync(
        ApplicationUser user, IEnumerable<string> recoveryCodes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(recoveryCodes);

        var hashes = recoveryCodes.Select(CalcularHash);
        return GuardarHashesAsync(user, hashes, cancellationToken);
    }

    public override async Task<bool> RedeemCodeAsync(
        ApplicationUser user, string code, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(code);

        var hashes = await LeerHashesAsync(user, cancellationToken);
        var normalizado = Normalizar(code);
        if (normalizado.Length == 0) return false;

        var coincidente = hashes.FirstOrDefault(h => Coincide(h, normalizado));
        if (coincidente is null) return false;

        await GuardarHashesAsync(user, hashes.Where(h => !ReferenceEquals(h, coincidente)), cancellationToken);
        return true;
    }

    public override async Task<int> CountCodesAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        return (await LeerHashesAsync(user, cancellationToken)).Count;
    }

    /// <summary>
    /// Mayúsculas, sin espacios ni guiones: los códigos que genera Identity son
    /// <c>XXXXX-XXXXX</c> sobre un alfabeto sin ambigüedades, y quien los copia a
    /// mano o desde un fichero no debe fallar por el guion o por la caja.
    /// </summary>
    internal static string Normalizar(string codigo) =>
        new(codigo.Where(c => !char.IsWhiteSpace(c) && c != '-').Select(char.ToUpperInvariant).ToArray());

    private async Task<List<string>> LeerHashesAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var valor = await GetTokenAsync(user, ProveedorInterno, NombreTokenCodigosRecuperacion, cancellationToken);
        if (string.IsNullOrEmpty(valor)) return [];

        return valor.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Where(h => h.StartsWith(PrefijoFormato, StringComparison.Ordinal))
            .ToList();
    }

    private Task GuardarHashesAsync(ApplicationUser user, IEnumerable<string> hashes, CancellationToken cancellationToken) =>
        SetTokenAsync(user, ProveedorInterno, NombreTokenCodigosRecuperacion, string.Join(";", hashes), cancellationToken);

    private static string CalcularHash(string codigo)
    {
        var sal = RandomNumberGenerator.GetBytes(BytesSal);
        var hash = Derivar(Normalizar(codigo), sal);
        return $"{PrefijoFormato}{Convert.ToBase64String(sal)}${Convert.ToBase64String(hash)}";
    }

    private static bool Coincide(string almacenado, string codigoNormalizado)
    {
        var partes = almacenado[PrefijoFormato.Length..].Split('$');
        if (partes.Length != 2) return false;

        byte[] sal, esperado;
        try
        {
            sal = Convert.FromBase64String(partes[0]);
            esperado = Convert.FromBase64String(partes[1]);
        }
        catch (FormatException)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(Derivar(codigoNormalizado, sal), esperado);
    }

    private static byte[] Derivar(string codigoNormalizado, byte[] sal) =>
        Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(codigoNormalizado), sal, Iteraciones, HashAlgorithmName.SHA256, BytesHash);
}

/// <summary>La fila de <c>app_estado_cuenta_emisora</c>: solo lo que decide si la cuenta respalda una clave de API.</summary>
public sealed record EstadoCuentaEmisora
{
    public DateTimeOffset? FinBloqueo { get; init; }
    public DateTime? ClavesApiValidasDesdeUtc { get; init; }
}
