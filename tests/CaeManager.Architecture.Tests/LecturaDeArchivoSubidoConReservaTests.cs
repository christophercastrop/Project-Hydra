using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// T8b H3 (OWASP API4:2023, ASVS 4.0.3 V12.1.1, CWE-400): un archivo subido por <c>InputFile</c> se lee con
/// <c>CaeManager.Web.Documentos.ArchivoSubidoReservado.LeerAsync</c>, que reserva su sitio en el presupuesto de memoria del
/// proceso antes de pedir un byte al navegador. El presupuesto es compartido entre Tenants: un lector que copia el flujo a
/// memoria sin reservar deja a todos sin memoria con unas pocas subidas simultáneas.
///
/// <para>
/// Este trinquete falla si <c>OpenReadStream(</c> aparece en <c>src/</c> fuera de <see cref="FicheroPermitido"/> y de las
/// excepciones congeladas, o si una excepción cambia su número de lectores. La lista solo puede encoger: al migrar un
/// lector, se quita su entrada en la misma PR (el test falla si la entrada sobra).
/// </para>
///
/// <para>
/// Qué ve: el identificador <c>OpenReadStream</c> (llamada o grupo de método) en el código de <c>.cs</c> y <c>.razor</c>,
/// también detrás de un comentario de bloque cerrado en la misma línea. Qué no ve: las líneas de comentario (<c>//</c>,
/// <c>///</c>, <c>*</c>, <c>/*</c>, <c>@*</c>), que se descartan para no contar la documentación; una llamada por reflexión
/// o por una cadena; o un lector que lea por otra API que no sea <c>IBrowserFile.OpenReadStream</c>. Un comentario al
/// final de una línea de código cuenta (falso positivo, del lado seguro). Tampoco juzga si el lector permitido reserva
/// bien: eso lo prueban <c>ArchivoSubidoReservadoTests</c> y los tests bUnit de cada pantalla.
/// </para>
/// </summary>
public class LecturaDeArchivoSubidoConReservaTests
{
    private const string FicheroPermitido = "src/CaeManager.Web/Documentos/ArchivoSubidoReservado.cs";

    private const string PendienteDeMigrar =
        "Lee el archivo entero a memoria sin reservar del presupuesto. Pendiente de migrar a ArchivoSubidoReservado (siguiente incremento de T8b H3).";

    private const string ATemporalEnDisco =
        "Copia el flujo por trozos a un temporal en disco (AlmacenTemporalSubidaMasiva.GuardarAsync): no carga el archivo entero en memoria.";

    /// <summary>Lectores congelados a 2026-12-02 (personal/main 614319c5e más esta PR), con su número de llamadas y su motivo.</summary>
    private static readonly IReadOnlyDictionary<string, (int Llamadas, string Motivo)> ExcepcionesCongeladas =
        new Dictionary<string, (int, string)>(StringComparer.Ordinal)
        {
            ["src/CaeManager.Web/Features/Blindaje42/Components/DrawerBlindaje42.razor"] = (1, PendienteDeMigrar),
            ["src/CaeManager.Web/Features/Documentos/Components/PlantillasTab.razor.cs"] = (1, PendienteDeMigrar),
            ["src/CaeManager.Web/Features/Subcontratas/Components/DrawerVerificacionExternaSubcontrata.razor"] = (1, PendienteDeMigrar),
            ["src/CaeManager.Web/Features/Subcontratas/Components/SubcontrataWorkspacePanel.razor"] = (1, PendienteDeMigrar),
            ["src/CaeManager.Web/Features/Configuracion/Pages/OrganizacionLogo.razor.cs"] = (1,
                "Imagen con tope propio, leída a memoria sin reservar del presupuesto. Pendiente de migrar a ArchivoSubidoReservado."),
            ["src/CaeManager.Web/Features/Empresas/Components/PestanaSelloEmpresa.razor"] = (1,
                "Imagen con tope propio, leída a memoria sin reservar del presupuesto. Pendiente de migrar a ArchivoSubidoReservado."),
            ["src/CaeManager.Web/Features/Usuarios/Pages/MiFirma.razor.cs"] = (1,
                "Imagen con tope propio, leída a memoria sin reservar del presupuesto. Pendiente de migrar a ArchivoSubidoReservado."),
            ["src/CaeManager.Web/Features/Comunicaciones/AdjuntosCorreo.cs"] = (1,
                "Adjuntos de correo con tope total propio (LimitesAdjuntosCorreo), leídos a memoria sin reservar del presupuesto. Pendiente de migrar."),
            ["src/CaeManager.Web/Features/Inbound/TenantTec/Components/SubirDocumento.razor"] = (1,
                "Abre el flujo y se lo entrega a SubidaDocumentoTenantTecConBackend, que reserva Size × factor del presupuesto antes de leerlo."),
            ["src/CaeManager.Web/Features/Documentos/Components/DrawerGestionDocumento.razor.cs"] = (1,
                "Reserva del presupuesto Size × factor del lote entero antes de abrir ningún flujo (varios archivos en una sola reserva)."),
            ["src/CaeManager.Web/Features/Documentos/Pages/SubidaMasiva.razor.cs"] = (1, ATemporalEnDisco),
            ["src/CaeManager.Web/Features/HerramientasPdf/Pages/DividirPdf.razor.cs"] = (1, ATemporalEnDisco),
            ["src/CaeManager.Web/Features/HerramientasPdf/Pages/FotoAPdf.razor.cs"] = (1, ATemporalEnDisco),
            ["src/CaeManager.Web/Features/HerramientasPdf/Pages/UnirPdf.razor.cs"] = (1, ATemporalEnDisco),
        };

    // Sin exigir el paréntesis: también cuenta el grupo de método (Func<long, CancellationToken, Stream> abrir = a.OpenReadStream).
    private static readonly Regex Llamada = new(@"\bOpenReadStream\b", RegexOptions.Compiled);

    [Fact]
    public void OpenReadStream_solo_se_llama_desde_ArchivoSubidoReservado_y_las_excepciones_congeladas()
    {
        var medido = Medir(RaizDelRepositorio());

        medido.Should().ContainKey(FicheroPermitido,
            "control positivo: si el detector no ve la lectura de ArchivoSubidoReservado, no puede ver ninguna otra");

        var fuera = medido.Where(m => m.Key != FicheroPermitido)
            .ToDictionary(m => m.Key, m => m.Value, StringComparer.Ordinal);
        var congeladas = ExcepcionesCongeladas.ToDictionary(e => e.Key, e => e.Value.Llamadas, StringComparer.Ordinal);

        fuera.Should().BeEquivalentTo(congeladas,
            "un archivo subido se lee con ArchivoSubidoReservado.LeerAsync (reserva antes de leer). Un lector nuevo no entra en " +
            "la lista: se migra. Si migraste uno de la lista, quita su entrada en la misma PR");
    }

    [Fact]
    public void Cada_excepcion_dice_su_motivo()
    {
        ExcepcionesCongeladas.Values.Should().OnlyContain(e => e.Llamadas > 0 && !string.IsNullOrWhiteSpace(e.Motivo));
    }

    [Theory]
    [InlineData("await using var flujo = archivo.OpenReadStream(LimitesArchivoSubido.TamanoMaximoBytes);")]
    [InlineData("() => archivo.OpenReadStream (max, token),")]
    [InlineData("@{ var s = File.OpenReadStream(10); }")]
    [InlineData("Func<long, CancellationToken, Stream> abrir = archivo.OpenReadStream;")]
    [InlineData("/* x */ await using var f = a.OpenReadStream(1);")]
    [InlineData("@* x *@ var f = a.OpenReadStream(1);")]
    public void El_detector_ve_la_llamada(string linea)
    {
        Contar(linea).Should().Be(1);
    }

    [Theory]
    [InlineData("// OpenReadStream(max) lanza IOException al superar el máximo.")]
    [InlineData("/// (<c>IBrowserFile.OpenReadStream(maxAllowedSize)</c> y la comprobación previa")]
    [InlineData("@* archivo.OpenReadStream(max) *@")]
    [InlineData("public Stream OpenReadStreamAsync(long max) => null;")]
    public void El_detector_no_cuenta_comentarios_ni_otros_nombres(string linea)
    {
        Contar(linea).Should().Be(0);
    }

    private static int Contar(string texto) =>
        texto.Split('\n')
            // Los comentarios de bloque que abren y cierran en la misma línea se quitan sin perder el código que los rodea.
            .Select(l => ComentarioEnLinea.Replace(l, " ").TrimStart())
            .Where(l => !(l.StartsWith("//", StringComparison.Ordinal) || l.StartsWith('*') || l.StartsWith("/*", StringComparison.Ordinal)
                || l.StartsWith("@*", StringComparison.Ordinal)))
            .Sum(l => Llamada.Matches(l).Count);

    private static readonly Regex ComentarioEnLinea = new(@"/\*.*?\*/|@\*.*?\*@", RegexOptions.Compiled);

    private static Dictionary<string, int> Medir(string raiz) =>
        Directory.EnumerateFiles(Path.Combine(raiz, "src"), "*.*", SearchOption.AllDirectories)
            .Where(a => a.EndsWith(".cs", StringComparison.Ordinal) || a.EndsWith(".razor", StringComparison.Ordinal))
            .Select(a => Path.GetRelativePath(raiz, a).Replace('\\', '/'))
            .Where(r => !r.Split('/').Any(parte => parte is "bin" or "obj"))
            .Select(r => (Ruta: r, Llamadas: Contar(File.ReadAllText(Path.Combine(raiz, r)))))
            .Where(x => x.Llamadas > 0)
            .ToDictionary(x => x.Ruta, x => x.Llamadas, StringComparer.Ordinal);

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
