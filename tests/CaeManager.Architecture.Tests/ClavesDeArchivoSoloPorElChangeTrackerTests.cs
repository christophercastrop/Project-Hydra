using System.Text.RegularExpressions;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// <c>TomaDeArchivoApuntadoInterceptor</c> quita el apunte de una clave de archivo cuando una fila la estrena, y solo ve lo que
/// se guarda por el <c>ChangeTracker</c>. Una escritura masiva de EF, SQL directo, una función de la base o una migración que
/// escribiera una de esas columnas dejaría el apunte puesto, y un barrido podría cruzarse con ella. Aquí se congela el
/// inventario de esas vías: hoy, solo una migración ya aplicada, que copia a otra fila una clave que ya estaba en uso.
///
/// <para>
/// Se busca por el nombre de la columna, sin mirar la tabla: de más solo obliga a clasificar un caso. No ve un nombre de columna
/// compuesto en ejecución. Que estos sean todos los nombres lo comprueba <c>ColumnasDeArchivoEnElRecuentoTests</c>.
/// </para>
/// </summary>
public class ClavesDeArchivoSoloPorElChangeTrackerTests
{
    private const string Columnas =
        "(?:ArchivoUrl|ArchivoOriginalUrl|ImagenUrl|UbicacionFichero|LogoArchivoClave|EvidenciaArchivoRuta)";

    /// <summary>Donde acaba una sentencia: su punto y coma o la cadena que la contiene.</summary>
    private const string HastaElFinal = "(?:(?!;|\"\"\"[\\s,)]).)*?";

    private static readonly Regex EscrituraFueraDelChangeTracker = new(
        // UPDATE … SET … columna = (también el DO UPDATE SET de un INSERT, que no lleva tabla)
        $@"\bSET\b(?:(?!;|\bWHERE\b|""""""[\s,)]).)*?\b{Columnas}\b""*\s*=" +
        // INSERT INTO tabla (… columna …), MERGE … INSERT (… columna …) y COPY tabla (… columna …)
        $@"|\b(?:INSERT(?:\s+INTO\s+[^\s(]+)?|COPY\s+[^\s(]+)\s*\([^)]*\b{Columnas}\b" +
        // ExecuteUpdate con la columna, tipada o por nombre
        $@"|\bSetProperty\s*\({HastaElFinal}\b{Columnas}\b" +
        // Datos de una migración
        $@"|\.(?:InsertData|UpdateData)\s*\({HastaElFinal}""{Columnas}""",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Dictionary<string, int> Inventario = new()
    {
        // Al archivar un tipo de documento, el sustituto hereda en cada Centro el archivo del archivado. La fila de origen lo
        // conserva, así que la clave ya estaba en uso y tiene su referencia.
        ["src/CaeManager.Migrations.PostgreSQL/Migrations/20261022180000_RevisaCatalogoTiposDocumentoGruposYArchivado.cs"] = 2
    };

    [Fact]
    public void Ninguna_via_nueva_escribe_una_clave_de_archivo_sin_pasar_por_el_ChangeTracker()
    {
        var raiz = RaizDelRepositorio();
        var encontradas = new[] { "src", "deploy", "scripts" }
            .Select(carpeta => Path.Combine(raiz, carpeta)).Where(Directory.Exists)
            .SelectMany(carpeta => Directory.EnumerateFiles(carpeta, "*", SearchOption.AllDirectories))
            .Where(EsFuente)
            .Select(f => (Ruta: Path.GetRelativePath(raiz, f).Replace('\\', '/'), Veces: Contar(f)))
            .Where(f => f.Veces > 0)
            .ToDictionary(f => f.Ruta, f => f.Veces);

        encontradas.Should().BeEquivalentTo(Inventario,
            "una clave de archivo se escribe con SaveChanges, que toma su apunte; si esta vía no puede, tiene que quitar el apunte " +
            "en su misma transacción y comprobar que el archivo está, y entonces se añade aquí con su motivo");
    }

    [Theory]
    [InlineData("""await db.Documentos.ExecuteUpdateAsync(s => s.SetProperty(d => d.ArchivoUrl, clave));""")]
    [InlineData("""s.SetProperty(d => EF.Property<string>(d, "ImagenUrl"), clave)""")]
    [InlineData("""UPDATE "Documentos" SET "Version" = 1, "ArchivoUrl" = @clave WHERE "Id" = @id""")]
    [InlineData("""UPDATE ""Tenants"" AS t SET ""LogoArchivoClave"" = NULL""")]
    [InlineData("""update documentos set archivourl = 'x'""")]
    [InlineData("""INSERT INTO "SellosEmpresa" ("Id", "ImagenUrl") VALUES (1, 'x')""")]
    [InlineData("""INSERT INTO "TiposDocumentoCentros" ("Id") VALUES (1) ON CONFLICT DO UPDATE SET "ArchivoUrl" = EXCLUDED."ArchivoUrl" """)]
    [InlineData("""MERGE INTO a USING b ON c WHEN NOT MATCHED THEN INSERT ("Id", "ArchivoUrl") VALUES (1, 'x')""")]
    [InlineData("""COPY "Documentos" ("Id", "ArchivoUrl") FROM STDIN""")]
    [InlineData("""migrationBuilder.InsertData(table: "Documentos", columns: ["Id", "ArchivoUrl"], values: [1, "x"]);""")]
    public void El_patron_reconoce_cada_via(string fuente) =>
        EscrituraFueraDelChangeTracker.IsMatch(fuente).Should().BeTrue();

    [Theory]
    [InlineData("""UPDATE "Documentos" SET "Version" = 1 WHERE "ArchivoUrl" = @clave""")]
    [InlineData("""INSERT INTO "Copias" ("Id") SELECT "Id" FROM "Documentos" WHERE "ArchivoUrl" IS NOT NULL""")]
    [InlineData("""documento.ArchivoUrl = clave; await unidad.SaveChangesAsync();""")]
    [InlineData("""s.SetProperty(d => d.Version, 2); var url = d.ArchivoUrl;""")]
    public void El_patron_no_confunde_leer_con_escribir(string fuente) =>
        EscrituraFueraDelChangeTracker.IsMatch(fuente).Should().BeFalse();

    private static int Contar(string fichero)
    {
        var texto = File.ReadAllText(fichero);
        return EscrituraFueraDelChangeTracker.Count(
            fichero.EndsWith(".cs", StringComparison.Ordinal) ? LimpiadorDeComentarios.Quitar(texto, razor: false)
            : fichero.EndsWith(".razor", StringComparison.Ordinal) ? LimpiadorDeComentarios.Quitar(texto, razor: true)
            : texto);
    }

    /// <summary>Sin los modelos generados de las migraciones, que nombran las columnas y no escriben datos.</summary>
    private static bool EsFuente(string fichero)
    {
        var partes = fichero.Split(Path.DirectorySeparatorChar);
        return Path.GetExtension(fichero) is ".cs" or ".razor" or ".sql" or ".sh"
            && !partes.Contains("bin") && !partes.Contains("obj")
            && !fichero.EndsWith(".Designer.cs", StringComparison.Ordinal)
            && !fichero.EndsWith("ModelSnapshot.cs", StringComparison.Ordinal);
    }

    private static string RaizDelRepositorio()
    {
        var actual = new DirectoryInfo(AppContext.BaseDirectory);
        while (actual is not null && !File.Exists(Path.Combine(actual.FullName, "CaeManager.slnx")))
            actual = actual.Parent;
        return actual?.FullName ?? throw new InvalidOperationException("No se encontró la raíz del repositorio.");
    }
}
