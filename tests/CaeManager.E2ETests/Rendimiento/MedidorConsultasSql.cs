using System.Text.RegularExpressions;

namespace CaeManager.E2ETests.Rendimiento;

/// <summary>
/// Cuenta los comandos SQL que el servidor ejecutó entre dos instantes, leyendo
/// los ficheros de log de su fixture (patrón exclusivo,
/// un fichero por fixture desde REC-216).
///
/// <para>
/// Conserva todos los comandos para contrastarlos con Serilog. Solo separa
/// del presupuesto los que el observador identifica como trabajo de Sistema.
/// Cuentan las peticiones, los circuitos y cualquier origen sin identificar.
/// </para>
///
/// <para>
/// Lee desde la marca y continúa por los ficheros posteriores en el orden
/// de nombres diarios de Serilog. Una pérdida, truncado o nueva rotación
/// durante la lectura lanza para no devolver un recuento incompleto.
/// </para>
/// </summary>
public sealed partial class MedidorConsultasSql(string directorioLogs, string patronFicheroLog)
{
    private const string MarcaDeComando = "Executed DbCommand";

    public readonly record struct Marca(string? Fichero, long Desplazamiento);

    /// <summary>Una entrada «Executed DbCommand»: su SQL (lo que sigue al primer salto tras la cabecera).</summary>
    public sealed record ComandoSql(string Sql)
    {
        public bool EsDeFondo { get; init; }
        public bool EsAjustePorTenant => Sql.Contains("set_config", StringComparison.OrdinalIgnoreCase);
    }

    public Marca MarcarAhora()
    {
        var fichero = FicheroVigente();
        return new Marca(fichero, fichero is null ? 0 : TamanoDe(fichero));
    }

    /// <summary>
    /// Espera a que el log deje de crecer durante <paramref name="silencio"/>:
    /// una navegación mejorada termina su segunda pasada (la del circuito)
    /// DESPUÉS de que el DOM parezca asentado, y NetworkIdle no la ve porque
    /// el circuito habla por WebSocket.
    /// </summary>
    public async Task EsperarSilencioAsync(TimeSpan silencio, TimeSpan presupuesto)
    {
        var limite = DateTime.UtcNow + presupuesto;
        var ultimo = (Fichero: (string?)null, Tamano: -1L);
        var desde = DateTime.UtcNow;
        while (DateTime.UtcNow < limite)
        {
            var fichero = FicheroVigente();
            var tamano = fichero is null ? 0 : TamanoDe(fichero);
            if ((fichero, tamano) != ultimo)
            {
                ultimo = (fichero, tamano);
                desde = DateTime.UtcNow;
            }
            else if (DateTime.UtcNow - desde >= silencio)
            {
                return;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException(
            $"El log del servidor no se quedó quieto {silencio.TotalMilliseconds} ms en {presupuesto.TotalSeconds} s: el servidor sigue trabajando y el recuento no sería de una navegación completa.");
    }

    public IReadOnlyList<ComandoSql> ComandosDesde(Marca marca)
    {
        var ficheros = FicherosOrdenados();
        var inicio = marca.Fichero is null ? 0 : Array.FindIndex(ficheros,
            f => string.Equals(f, marca.Fichero, StringComparison.OrdinalIgnoreCase));
        if (inicio < 0)
            throw new InvalidOperationException("El fichero de la marca desapareció: el recuento estaría incompleto.");

        var texto = new System.Text.StringBuilder();
        for (var i = inicio; i < ficheros.Length; i++)
        {
            using var flujo = new FileStream(ficheros[i], FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var desplazamiento = i == inicio ? marca.Desplazamiento : 0;
            if (flujo.Length < desplazamiento)
                throw new InvalidOperationException("El log se truncó desde la marca: el recuento estaría incompleto.");
            flujo.Seek(desplazamiento, SeekOrigin.Begin);
            using var lector = new StreamReader(flujo);
            texto.AppendLine(lector.ReadToEnd());
        }

        // Solo importa el tramo leido (del fichero marcado en adelante): la retencion de Serilog
        // puede borrar ficheros anteriores a la marca sin afectar al recuento.
        var despues = FicherosOrdenados();
        var cambio = ficheros.Length == 0
            ? despues.Length != 0
            : !ficheros.Skip(inicio).SequenceEqual(
                despues.SkipWhile(f => !string.Equals(f, ficheros[inicio], StringComparison.OrdinalIgnoreCase)),
                StringComparer.OrdinalIgnoreCase);
        if (cambio)
            throw new InvalidOperationException("Los ficheros de log cambiaron durante la lectura: repite la medición.");

        var comandos = new List<ComandoSql>();
        foreach (var entrada in EntradasDeLog(texto.ToString()))
        {
            // El registro escribe en una línea los saltos del mensaje, con su código (FormatoDeTextoDelRegistro).
            var lineas = entrada.Replace(@"\r\n", "\n").Replace(@"\n", "\n").Split('\n');
            if (!lineas[0].Contains(MarcaDeComando, StringComparison.Ordinal))
                continue;

            // EF parte el SQL en varias líneas; se compacta para que un
            // fragmento como «SELECT count(*)::int FROM "Empresas"» case.
            comandos.Add(new ComandoSql(EspaciosRepetidos().Replace(string.Join(' ', lineas.Skip(1)), " ").Trim())
            {
                EsDeFondo = CabeceraDeSistema().IsMatch(lineas[0]),
            });
        }

        return comandos;
    }

    /// <summary>
    /// Comandos de navegación cuyo texto contiene <paramref name="fragmentoSql"/>,
    /// sin contar los <c>set_config</c> del tenant.
    /// </summary>
    public static int Contar(IEnumerable<ComandoSql> comandos, string fragmentoSql) =>
        comandos.Count(c => !c.EsDeFondo && !c.EsAjustePorTenant && c.Sql.Contains(fragmentoSql, StringComparison.Ordinal));

    /// <summary>
    /// Todos los comandos de navegación, <b>con</b> los <c>set_config</c> del Tenant. Cada uno es una ida y vuelta a la base. Es la
    /// cuenta del presupuesto de comandos totales por navegación (R-14); <see cref="Contar"/>, en cambio, acota a la
    /// consulta de una pantalla y los excluye.
    /// </summary>
    public static int ContarTotal(IEnumerable<ComandoSql> comandos) => comandos.Count(c => !c.EsDeFondo);

    /// <summary>Si el total de comandos supera el presupuesto (el límite exacto cabe: <c>total == techo</c> no excede).</summary>
    public static bool Excede(IEnumerable<ComandoSql> comandos, int techo) => ContarTotal(comandos) > techo;

    /// <summary>
    /// Los comandos agrupados por su forma (los <paramref name="largo"/> primeros caracteres del SQL y, si es más largo,
    /// el tramo que empieza en su primer <c>FROM</c>, para que dos SELECT con la misma lista de columnas y distinta
    /// tabla no se funan; los <c>set_config</c> juntos), del más repetido al menos: lo que el mensaje de un presupuesto
    /// excedido enseña para saber QUÉ se añadió, y lo que se mira para calibrar el techo.
    /// </summary>
    public static string Desglose(IEnumerable<ComandoSql> comandos, int largo = 70) => string.Join(" | ", comandos
        .Where(c => !c.EsDeFondo)
        .GroupBy(c => c.EsAjustePorTenant ? "set_config(tenant)" : FormaDe(c.Sql, largo))
        .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
        .Select(g => $"{g.Count()}x {g.Key}"));

    private static string FormaDe(string sql, int largo)
    {
        if (sql.Length <= largo)
            return sql;
        var desdeFrom = sql.IndexOf(" FROM ", StringComparison.Ordinal);
        return desdeFrom < 0
            ? sql[..largo] + "…"
            : sql[..Math.Min(largo, desdeFrom)] + "…" + sql[desdeFrom..Math.Min(sql.Length, desdeFrom + largo)];
    }

    // FileInfo.Length puede ir por detras del tamano real de un fichero que Serilog mantiene abierto;
    // un FileStream compartido lo lee del manejador.
    private static long TamanoDe(string fichero)
    {
        using var flujo = new FileStream(fichero, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return flujo.Length;
    }

    private string? FicheroVigente() => FicherosOrdenados().LastOrDefault();

    private string[] FicherosOrdenados() => Directory.Exists(directorioLogs)
        ? Directory.GetFiles(directorioLogs, patronFicheroLog).Order(StringComparer.Ordinal).ToArray()
        : [];

    // Serilog escribe cada evento empezando por «2026-09-20 12:34:56.789 +02:00 [INF]».
    // Las líneas de una traza, que van debajo, no empiezan así.
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} ", RegexOptions.Multiline)]
    private static partial Regex InicioDeEntrada();

    // Solo la cabecera del observador puede declarar el origen. Una marca
    // dentro del SQL o la ausencia de contexto HTTP nunca excluyen un comando.
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} [+-]\d{2}:\d{2} \[INF\] \[Actor=Sistema\] Executed DbCommand$")]
    private static partial Regex CabeceraDeSistema();

    [GeneratedRegex(@"\s+")]
    private static partial Regex EspaciosRepetidos();

    private static IEnumerable<string> EntradasDeLog(string texto)
    {
        var inicios = InicioDeEntrada().Matches(texto);
        for (var i = 0; i < inicios.Count; i++)
        {
            var desde = inicios[i].Index;
            var hasta = i + 1 < inicios.Count ? inicios[i + 1].Index : texto.Length;
            yield return texto[desde..hasta].TrimEnd('\r', '\n').Replace("\r", string.Empty);
        }
    }
}
