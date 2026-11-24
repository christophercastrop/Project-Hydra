using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// <c>CredencialesDemoInboundAdministrativa</c> escribe en un servidor que arranca como <c>Production</c> (staging) sin la guarda
/// de Development de <c>AccesoFisicoDemoSeeder</c>: crea una cuenta, evidencias y credenciales del Tenant TCE de la demo
/// Inbound. Sigue siendo correcta solo mientras (1) se alcance desde el modo de CLI <c>--emitir-credenciales-demo-inbound</c>
/// de <c>Program.cs</c>, que termina el proceso antes del arranque normal, (2) no nombre nada que envíe correo y (3) solo
/// añada: ninguna llamada que actualice o borre una fila, cambie una contraseña o quite un rol (decisión de Chris del
/// 2026-11-24). Mismo instrumento que <see cref="InboundDemoSoloDesdeElModoCliTests"/>; el comportamiento sobre una base real
/// lo prueba <c>CredencialesDemoInboundAdministrativaTests</c> en la suite de integración.
/// </summary>
public class CredencialesDemoInboundSoloDesdeElModoCliTests
{
    private const string Modo = "CredencialesDemoInboundAdministrativa";
    private const string BloqueDelModo = "if (args.Contains(CredencialesDemoInboundAdministrativa.ArgumentoEmitir))";

    [Fact]
    public void Solo_Program_invoca_el_modo()
    {
        var invocadores = FicherosDeCodigo()
            .Where(f => Texto(f).Contains(Modo + ".EmitirAsync(", StringComparison.Ordinal) ||
                        Texto(f).Contains(Modo + ".EjecutarAsync(", StringComparison.Ordinal))
            .Select(Relativa)
            .ToList();

        invocadores.Should().BeEquivalentTo(["src/CaeManager.Web/Program.cs"],
            "un hosted service, un seeder o un endpoint que lo llamara escribiría en un servidor real sin el modo de CLI que lo protege");
        Texto(Fichero()).Should().MatchRegex(@"internal static async Task<Resultado> EjecutarAsync\(",
            "si fuera público, otro ensamblado podría saltarse ValidarPrecondiciones");
    }

    [Fact]
    public void En_Program_el_modo_termina_el_proceso_con_su_codigo_de_salida_antes_de_toda_siembra_de_arranque()
    {
        var program = Texto(Path.Combine(RaizDelRepositorio(), "src", "CaeManager.Web", "Program.cs"));
        var (bloque, cierre) = BloqueDe(program, BloqueDelModo);
        var primeraSiembraDeArranque = program.IndexOf("IdentitySeeder.SeedAsync(", StringComparison.Ordinal);
        primeraSiembraDeArranque.Should().BeGreaterThan(-1, "control positivo: el instrumento ve la siembra de arranque");

        bloque.Should().Contain(Modo + ".EmitirAsync(");
        bloque.Should().Contain("Environment.ExitCode = " + Modo + ".Informar(",
            "el código de salida sale de la autoverificación: si no llegara a ExitCode, un recorrido incompleto terminaría con 0");
        bloque.TrimEnd().Should().EndWith("return;", "sin return; el proceso seguiría al arranque normal");
        Regex.IsMatch(bloque, @"catch \(Exception ex\)\s*\{\s*Console\.Error\.WriteLine\(" + Regex.Escape(Modo + ".MensajeDeInterrupcion(ex)") + @"\);\s*Environment\.ExitCode = 1;\s*\}")
            .Should().BeTrue("un fallo a mitad sale con 1 y con el mensaje de cómo reanudar");
        Regex.Matches(bloque, @"\bcatch\b").Count.Should().Be(1);
        Regex.Count(program, Regex.Escape(Modo + ".EmitirAsync(")).Should().Be(1);
        cierre.Should().BeLessThan(primeraSiembraDeArranque);
    }

    [Fact]
    public void No_nombra_nada_que_envie_correo()
    {
        var codigo = SinComentarios(Texto(Fichero()));
        codigo.Should().Contain("userManager.CreateAsync(", "control positivo: el instrumento lee el alta de la cuenta");

        foreach (var prohibido in new[]
                 {
                     "IEmailService", "IEmailSender", "EnviarAsync(", "ISender", "IMediator", ".Send(", "Command(",
                     "GeneratePasswordResetTokenAsync", "GenerateEmailConfirmationTokenAsync", "Invitacion",
                 })
            codigo.Should().NotContain(prohibido, "el modo corre en staging, donde el SMTP es real");
    }

    /// <summary>
    /// Solo añadir, como propiedad del texto: ninguna llamada de EF o de Identity que actualice o borre. El único borrado
    /// permitido es el de la copia de un PDF que no llegó a tener fila (<c>almacen.EliminarAsync</c>, como en el producto).
    /// </summary>
    [Fact]
    public void Solo_anade_ninguna_llamada_actualiza_o_borra_una_fila()
    {
        var codigo = SinComentarios(Texto(Fichero()));
        codigo.Should().Contain(".Add(", "control positivo: el instrumento ve las altas");

        foreach (var prohibido in new[]
                 {
                     ".Update(", ".UpdateRange(", ".Remove(", ".RemoveRange(", ".Attach(", "ExecuteUpdate", "ExecuteDelete",
                     "ExecuteSqlRaw", "ExecuteSqlInterpolated", "SqlQuery", "EntityState.Modified", "EntityState.Deleted",
                     "UpdateAsync(", "DeleteAsync(", "SetPasswordAsync", "ResetPasswordAsync", "RemovePasswordAsync", "AddPasswordAsync",
                     "ChangePasswordAsync", "RemoveFromRole", "SetEmailAsync", "SetUserNameAsync", "SetLockout", "SetTwoFactor",
                     "CorregirVigencia", "Actualizar(", "Revocar(", "Regenerar(", "Rechazar(", "Revalidar(", "Finalizar(", "Renovar(",
                 })
            codigo.Should().NotContain(prohibido, "el modo solo añade (decisión de Chris del 2026-11-24)");

        Regex.Matches(codigo, @"\.EliminarAsync\(").Count.Should().Be(1, "solo la copia huérfana de una evidencia que no se guardó");
    }

    [Fact]
    public void Las_credenciales_y_las_evidencias_salen_de_los_metodos_de_dominio_del_producto()
    {
        var codigo = SinComentarios(Texto(Fichero()));

        codigo.Should().Contain("CredencialAcceso.Emitir(", "el método de dominio de EmitirCredencialCommand, con su auditoría");
        codigo.Should().Contain("EvidenciaInbound.Registrar(", "el método de dominio de RegistrarEvidenciaInboundCommand");
        codigo.Should().NotContain("new CredencialAcceso(").And.NotContain("new EvidenciaInbound(");
    }

    [Fact]
    public void Los_argumentos_y_las_claves_del_modo_son_los_que_documenta_la_PR()
    {
        var codigo = Texto(Fichero());

        codigo.Should().Contain("ArgumentoEmitir = \"--emitir-credenciales-demo-inbound\"");
        codigo.Should().Contain("Seccion = \"InboundCredencialesDemo\"");
        foreach (var clave in new[] { "ConfirmarEntorno", "DominioCorreo", "DirectorioCredenciales" })
            codigo.Should().Contain($"Seccion + \":{clave}\"");
    }

    private static string Fichero() =>
        Path.Combine(RaizDelRepositorio(), "src", "CaeManager.Infrastructure", "Persistence", "Seed", Modo + ".cs");

    private static string SinComentarios(string codigo) =>
        Regex.Replace(Regex.Replace(codigo, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline), @"//.*$", string.Empty, RegexOptions.Multiline);

    private static (string Bloque, int Cierre) BloqueDe(string texto, string marca)
    {
        var inicio = texto.IndexOf(marca, StringComparison.Ordinal);
        inicio.Should().BeGreaterThan(-1, $"control positivo: el bloque existe con esa forma ({marca})");

        var apertura = texto.IndexOf('{', inicio);
        var profundidad = 0;
        var cierre = -1;
        for (var i = apertura; i < texto.Length; i++)
        {
            if (texto[i] == '{') profundidad++;
            else if (texto[i] == '}' && --profundidad == 0) { cierre = i; break; }
        }

        cierre.Should().BeGreaterThan(apertura, "el bloque está delimitado por llaves balanceadas");
        return (texto[(apertura + 1)..cierre], cierre);
    }

    private static string Texto(string fichero) => File.ReadAllText(fichero);

    private static string Relativa(string fichero) => Path.GetRelativePath(RaizDelRepositorio(), fichero).Replace('\\', '/');

    private static IEnumerable<string> FicherosDeCodigo() =>
        Directory.EnumerateFiles(Path.Combine(RaizDelRepositorio(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") &&
                        !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));

    private static string RaizDelRepositorio()
    {
        var actual = new DirectoryInfo(AppContext.BaseDirectory);

        while (actual is not null && !File.Exists(Path.Combine(actual.FullName, "CaeManager.slnx")))
            actual = actual.Parent;

        return actual?.FullName ?? throw new InvalidOperationException(
            "No se encontró CaeManager.slnx subiendo desde " + AppContext.BaseDirectory +
            " — este test necesita el árbol fuente del repositorio.");
    }
}
