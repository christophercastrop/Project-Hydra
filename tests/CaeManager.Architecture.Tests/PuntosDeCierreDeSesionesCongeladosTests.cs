using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// <c>CerrarTodasAsync</c> y <c>CerrarLasDemasAsync</c> van por <c>app_revocar_sesiones_de_cuenta</c>,
/// que exige contexto firmado y el Tenant de la cuenta pero no que la cuenta sea quien firma: restablecer
/// la contraseña y «No he sido yo» llegan por un enlace de correo, sin sesión de ella. Autorizar es cosa
/// de quien llama, y la política <c>solo_la_propia_cuenta_revoca</c> ya no hace de red en este camino:
/// un punto de llamada nuevo revocaría las sesiones de cualquier cuenta del Tenant sin nada que lo pare.
/// Por eso cada punto de llamada se añade aquí a propósito, tras comprobar qué prueba que quien llama es
/// la cuenta.
/// </summary>
public class PuntosDeCierreDeSesionesCongeladosTests
{
    private static readonly string[] PuntosPermitidos =
    [
        // El enlace de «No he sido yo» llegado al buzón de la cuenta.
        "src/CaeManager.Infrastructure/Seguridad/VigilanciaInicioSesionService.cs: CerrarTodasAsync",
        // La propia cuenta autenticada: la toma de su cookie.
        "src/CaeManager.Web/Components/Account/CierreSesionEnServidor.cs: CerrarTodasAsync",
        // El enlace de restablecer, con su token ya verificado por Identity.
        "src/CaeManager.Web/Components/Account/Pages/RestablecerContrasena.razor.cs: CerrarTodasAsync",
        // El mismo enlace, antes de cambiar la credencial: su token verificado otra vez dentro del
        // cerrojo con la cuenta releída y la contraseña nueva admitida por la política. Con sesión
        // conservada nula, para no rotar el sello.
        "src/CaeManager.Web/Components/Account/Pages/RestablecerContrasena.razor.cs: CerrarLasDemasAsync",
        // La propia cuenta autenticada, tras acertar su contraseña actual y con la nueva admitida por
        // la política, antes de cambiarla.
        "src/CaeManager.Web/Components/Account/Pages/CambiarContrasena.razor: CerrarLasDemasAsync",
        // La misma cuenta, ya cambiada: segunda pasada, para lo abierto entre medias.
        "src/CaeManager.Web/Components/Account/Pages/CambiarContrasena.razor: CerrarLasDemasAsync",
        // La propia cuenta autenticada (NameIdentifier de su cookie, cuenta releída), fuera de una Sesión
        // Privilegiada, reautenticada y con el sello vigente, tras acertar un código de la clave TOTP que la
        // página le enseña (la guardada en la cuenta, no necesariamente nueva), antes de activar el segundo
        // factor (decisión de 2026-11-11); conserva su sesión por su talveg:sid.
        "src/CaeManager.Web/Components/Account/Pages/ConfigurarAutenticadorDosFactores.razor: CerrarLasDemasAsync",
        // La misma cuenta, ya activado: segunda pasada, para lo abierto entre medias.
        "src/CaeManager.Web/Components/Account/Pages/ConfigurarAutenticadorDosFactores.razor: CerrarLasDemasAsync",
        // La cuenta del paso a dos pasos que emitió el callback de Microsoft (cookie de Identity del segundo
        // factor), releída en la petición y sin contraseña ni login externo al cargarla, tras acertar un código
        // de la clave TOTP guardada en la cuenta (la que el GET del alta regenera y enseña; el POST no la
        // regenera), antes de activarlo en el alta previa a la primera
        // vinculación. Sin sesión conservada: la de este inicio aún no se ha emitido, y las que la cuenta
        // tuviera también se revocan.
        "src/CaeManager.Web/Components/Account/Pages/LoginCon2fa.razor: CerrarLasDemasAsync",
        // La misma cuenta, ya activado: segunda pasada.
        "src/CaeManager.Web/Components/Account/Pages/LoginCon2fa.razor: CerrarLasDemasAsync",
    ];

    /// <summary>
    /// Toda mención en código, con o sin paréntesis, para que un grupo de métodos o un delegado también
    /// cuente. Solo quedan fuera las dos declaraciones de cada método, por su <c>Task&lt;int&gt;</c>.
    /// </summary>
    private static readonly Regex Mencion = new(
        @"(?<!Task<int> )\b(?<metodo>CerrarTodasAsync|CerrarLasDemasAsync)\b", RegexOptions.Compiled);

    [Fact]
    public void Los_puntos_de_llamada_que_revocan_varias_sesiones_son_los_permitidos()
    {
        var raiz = RaizDelRepositorio();
        var separador = Path.DirectorySeparatorChar;

        var encontrados = Directory.EnumerateFiles(Path.Combine(raiz, "src"), "*.*", SearchOption.AllDirectories)
            .Where(a => a.EndsWith(".cs", StringComparison.Ordinal) || a.EndsWith(".razor", StringComparison.Ordinal))
            .Where(a => !a.Contains($"{separador}bin{separador}", StringComparison.Ordinal)
                && !a.Contains($"{separador}obj{separador}", StringComparison.Ordinal))
            .SelectMany(fichero => File.ReadLines(fichero)
                .Where(linea => !EsComentario(linea))
                .SelectMany(linea => Mencion.Matches(linea))
                .Select(m => $"{Path.GetRelativePath(raiz, fichero).Replace('\\', '/')}: {m.Groups["metodo"].Value}"))
            .ToList();

        encontrados.Should().BeEquivalentTo(PuntosPermitidos,
            "un punto de llamada nuevo tiene que autorizar por sí mismo que actúa la cuenta: la RLS no lo hará");
    }

    private static bool EsComentario(string linea)
    {
        var codigo = linea.TrimStart();
        return codigo.StartsWith("//", StringComparison.Ordinal) || codigo.StartsWith('*') || codigo.StartsWith("@*", StringComparison.Ordinal);
    }

    private static string RaizDelRepositorio()
    {
        var actual = new DirectoryInfo(AppContext.BaseDirectory);

        while (actual is not null && !File.Exists(Path.Combine(actual.FullName, "CaeManager.slnx")))
            actual = actual.Parent;

        return actual?.FullName
            ?? throw new DirectoryNotFoundException("No se encontró CaeManager.slnx subiendo desde el directorio de la prueba.");
    }
}
