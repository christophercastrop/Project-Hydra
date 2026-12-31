using CaeManager.Application.Plataforma;
using System.Security.Cryptography;
using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Infrastructure.FileStorage;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;

namespace CaeManager.Infrastructure.Inbound;

/// <summary>
/// Llavero de las claves ECDSA P-256 con las que se firma la credencial de acceso (AF-03). Una activa y, tras una
/// rotación ordinaria, las retiradas: una clave retirada solo verifica, y solo hasta 30 días después de la mayor fecha
/// máxima que firmó (<see cref="ConservacionClaveFirmaCredencial"/>, DECISION_LOG 2026-11-25); desde el día siguiente
/// <see cref="Vigentes"/> ya no la devuelve y la rotación siguiente la borra del fichero. La rotación de emergencia las
/// retira todas al momento. Cada clave lleva su <c>kid</c>. Rotar lo pide solo <c>RotarClaveFirmaCredencialesCommand</c> (O0-2).
///
/// La clave privada vive fuera del repositorio y de la base de datos: en un fichero JSON dentro del directorio del
/// llavero de Data Protection, con la privada protegida por Data Protection (que a su vez se cifra en reposo con el
/// certificado o KMS que ya configura <c>RegistroDataProtection</c>). La pública va en claro (no es secreta), pero el
/// conjunto de claves de confianza lleva una marca de integridad protegida por Data Protection: sin Data Protection ni se
/// firma ni se verifica, y un JSON manipulado se rechaza (no impide volver a una versión anterior del fichero: tras restaurar un backup posterior a una rotación de emergencia hay que repetirla). Sin tabla nueva ni migración.
///
/// Varios procesos (durante un relevo azul/verde conviven dos contenedores y el migrador monta el mismo volumen):
/// toda escritura toma un cerrojo de fichero, relee el estado del disco y escribe con un temporal único; las lecturas
/// recargan si el fichero cambió. Límite conocido: sigue siendo un fichero local; con el llavero de Data Protection en
/// S3 o con réplicas en máquinas distintas hace falta otro almacén (un incremento propio).
///
/// Fallo cerrado: un fichero ilegible NO se regenera —se emitiría con otra clave y todo lo ya impreso dejaría de
/// valer sin que nadie lo supiera—; se lanza <see cref="InvalidOperationException"/> y la verificación da «no válida».
/// </summary>
public sealed class LlaveroCredencialAcceso
{
    /// <summary><b>No renombrar</b>: dejaría ilegibles las privadas ya guardadas.</summary>
    public const string PropositoProtector = "CaeManager.Inbound.CredencialAcceso.Llavero.v1";

    private static readonly JsonSerializerOptions OpcionesJson = new() { WriteIndented = true };

    private readonly string _ruta;
    private readonly IDataProtector _protector;
    /// <summary>Lo que espera una escritura a que otro proceso suelte el cerrojo de fichero antes de rendirse.</summary>
    internal static readonly TimeSpan EsperaMaximaCandado = TimeSpan.FromSeconds(10);

    private readonly ILogger? _registrador;
    private readonly TimeProvider _reloj;
    private readonly object _cerrojo = new();
    private List<ClaveLlavero>? _claves;
    private (bool Existe, DateTime Escritura, long Longitud) _sello;
    private (bool Existe, DateTime Escritura, long Longitud) _selloAvisado;
    private (bool Existe, DateTime Escritura, long Longitud)? _selloAsegurado;
    private bool _avisadoSinVolcado;

    /// <summary>Cómo se vuelca la carpeta del llavero. Solo las pruebas lo cambian.</summary>
    internal Func<string, bool> VolcarCarpeta { get; init; } = SincronizacionDeCarpeta.Volcar;

    /// <param name="reloj">
    /// Fecha de creación de cada clave (<c>CreadaUtc</c>) y plazo de espera del cerrojo; la espera usa la marca monótona
    /// (<see cref="TimeProvider.GetTimestamp"/>), no la hora de pared, para que un ajuste del reloj no la acorte ni la alargue.
    /// </param>
    public LlaveroCredencialAcceso(
        string rutaFichero, IDataProtectionProvider proveedor, ILogger? registrador = null, TimeProvider? reloj = null)
    {
        _ruta = rutaFichero;
        _protector = proveedor.CreateProtector(PropositoProtector);
        _registrador = registrador;
        _reloj = reloj ?? TimeProvider.System;
    }

    /// <summary><c>PrivadaProtegida</c> queda vacía al pasar a anterior: ya solo verifica.</summary>
    internal sealed record ClaveLlavero(
        string Kid, bool Activa, DateTime CreadaUtc, string SpkiBase64, string PrivadaProtegida, DateOnly? MaxFechaFirmada);

    internal sealed record FicheroLlavero(int Version, List<ClaveLlavero> Claves, string? Integridad);

    /// <summary>
    /// Claves que verifican <paramref name="hoy"/> (día de negocio de Europe/Madrid): la activa y las retiradas dentro de su
    /// plazo de <see cref="ConservacionClaveFirmaCredencial"/>. Una retirada vencida deja de verificar aunque nadie rote.
    /// </summary>
    internal IReadOnlyList<ClaveLlavero> Vigentes(DateOnly hoy)
    {
        lock (_cerrojo)
            return [.. Refrescar().Where(c => c.Activa || ConservacionClaveFirmaCredencial.SigueVerificando(c.MaxFechaFirmada, hoy))];
    }

    /// <summary>Un <c>kid</c> aleatorio de 16 caracteres hexadecimales en minúscula.</summary>
    public static string NuevoKid() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

    /// <summary>
    /// La clave activa y su privada en claro (el llamador la desecha), y anota que ha firmado hasta
    /// <paramref name="fechaMaxima"/>. Crea la primera clave si el llavero está vacío.
    /// </summary>
    internal (string Kid, ECDsa Privada) ActivaParaFirmar(DateOnly fechaMaxima)
    {
        lock (_cerrojo)
        {
            ClaveLlavero activa = null!;
            Mutar(claves =>
            {
                var actual = claves.FirstOrDefault(c => c.Activa);
                if (actual is null)
                {
                    actual = NuevaClave();
                    claves.Add(actual);
                    _registrador?.LogWarning(
                        "Se crea la primera clave de firma de credenciales de acceso (kid {Kid}). Si ya había credenciales emitidas, " +
                        "el llavero se perdió (¿volumen, ruta o restauración de backup?) y dejan de valer.", actual.Kid);
                }

                if (actual.MaxFechaFirmada is null || actual.MaxFechaFirmada < fechaMaxima)
                    actual = actual with { MaxFechaFirmada = fechaMaxima };

                claves[claves.FindIndex(c => c.Activa)] = actual;
                activa = actual;
                return true;
            });

            var ecdsa = ECDsa.Create();
            try
            {
                ecdsa.ImportPkcs8PrivateKey(Convert.FromBase64String(_protector.Unprotect(activa.PrivadaProtegida)), out _);
                return (activa.Kid, ecdsa);
            }
            catch
            {
                ecdsa.Dispose();
                throw;
            }
        }
    }

    /// <summary>
    /// Nace una activa nueva (con <paramref name="kidNuevo"/> si se da); la activa pasa a retirada, sin privada en el
    /// fichero, y se conservan las retiradas que aún verifican <paramref name="hoy"/> (el día de negocio de Europe/Madrid,
    /// el mismo con el que se compara la fecha máxima) según <see cref="ConservacionClaveFirmaCredencial"/>; el resto se
    /// borra. Borrarla deja sin registrar la salida sobre una entrada abierta con un token firmado por ella (ver
    /// <see cref="CaeManager.Application.Inbound.CredencialesAcceso.CredencialVerificada.Cubre"/>).
    /// Con <paramref name="kidNuevo"/> ya activo no cambia nada: un reintento no rota dos veces. Con ese <c>kid</c> todavía
    /// en el fichero del llavero pero ya retirado, otra rotación posterior lo relevó: lanza
    /// <see cref="RotacionDeClaveSustituidaException"/>. Solo si sigue en el fichero: una rotación ordinaria borra la clave
    /// retirada que nunca firmó, y si el <c>kid</c> ya se borró el reintento no lo reconoce como relevado y vuelve a rotar.
    /// </summary>
    // shortcut: un reintento cuyo kid ya se borró del fichero no se reconoce como relevado y vuelve a rotar, hasta que el llavero tenga almacén transaccional
    public void Rotar(DateOnly hoy, string? kidNuevo = null)
    {
        ExigirKidValido(kidNuevo);
        lock (_cerrojo)
        {
            Mutar(claves =>
            {
                if (kidNuevo is not null && claves.Any(c => c.Activa && c.Kid == kidNuevo))
                    return false;
                if (kidNuevo is not null && claves.Any(c => c.Kid == kidNuevo))
                    throw new RotacionDeClaveSustituidaException(kidNuevo);

                var conservadas = claves
                    .Where(c => ConservacionClaveFirmaCredencial.SigueVerificando(c.MaxFechaFirmada, hoy))
                    .Select(c => c with { Activa = false, PrivadaProtegida = "" });
                var nuevas = new List<ClaveLlavero> { NuevaClave(kidNuevo) };
                _registrador?.LogInformation("Inicio de rotación ordinaria de la firma de carnés. Kid={Kid}", nuevas[0].Kid);
                nuevas.AddRange(conservadas);
                claves.Clear();
                claves.AddRange(nuevas);
                return true;
            });
        }
    }

    internal (ClaveCarnesObservada Activa, DateTime? CreadaUtc) ConsultarActiva()
    {
        lock (_cerrojo)
        {
            var claves = LeerParaEmergencia(out var actual);
            return (actual, claves?.SingleOrDefault(c => c.Activa)?.CreadaUtc);
        }
    }

    /// <summary>La comprobación y la sustitución se hacen bajo el mismo cerrojo entre procesos.</summary>
    public void RotarDeEmergencia(string kidNuevo, ClaveCarnesObservada esperada)
    {
        ArgumentNullException.ThrowIfNull(kidNuevo);
        ExigirKidValido(kidNuevo);
        lock (_cerrojo)
        {
            using var candado = TomarCandado();
            var claves = LeerParaEmergencia(out var actual);
            if (claves is [{ Activa: true } unica] && unica.Kid == kidNuevo)
            {
                AsegurarNombre();
                return;
            }
            if (claves is not null && claves.Any(c => c.Kid == kidNuevo))
                throw new RotacionDeClaveSustituidaException(kidNuevo);
            if (actual != esperada)
                throw new ClaveCarnesCambiadaException();

            // Tras comprobar la confirmación y antes de publicar, dejar la intención por si
            // el proceso termina antes de confirmar la auditoría. El intento no acredita el cambio.
            _registrador?.LogInformation("Inicio de rotación de emergencia de la firma de carnés. Kid={Kid}", kidNuevo);
            Guardar([NuevaClave(kidNuevo)]);
        }
    }

    private List<ClaveLlavero>? LeerParaEmergencia(out ClaveCarnesObservada actual)
    {
        string? version = null;
        try
        {
            var claves = LeerDeDisco(out version);
            actual = new(claves.SingleOrDefault(c => c.Activa)?.Kid);
            return claves;
        }
        catch (InvalidOperationException) when (version is not null)
        {
            // Si falla la protección de datos, dos versiones diferentes pueden resultar ilegibles.
            // Solo se puede sustituir la que se confirmó. Sin poder leer el fichero no hay confirmación posible.
            actual = new(null, version);
            return null;
        }
    }

    private static void ExigirKidValido(string? kid)
    {
        if (kid is not null && !FormatoTokenCredencial.EsKidValido(kid))
            throw new ArgumentException("El kid de la clave nueva no tiene un formato válido.", nameof(kid));
    }

    private ClaveLlavero NuevaClave(string? kidNuevo = null)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var kid = kidNuevo ?? NuevoKid();
        return new ClaveLlavero(
            kid, Activa: true, _reloj.GetUtcNow().UtcDateTime,
            Convert.ToBase64String(ecdsa.ExportSubjectPublicKeyInfo()),
            _protector.Protect(Convert.ToBase64String(ecdsa.ExportPkcs8PrivateKey())),
            MaxFechaFirmada: null);
    }

    /// <summary>Cerrojo entre procesos, relectura del disco, mutación sobre una copia y escritura; la caché solo se actualiza si se publicó.</summary>
    private void Mutar(Func<List<ClaveLlavero>, bool> cambio)
    {
        using var candado = TomarCandado();
        var copia = new List<ClaveLlavero>(LeerDeDisco());
        if (cambio(copia) && CambioReal(copia))
            Guardar(copia);
        else
            AsegurarNombre();
    }

    private bool CambioReal(List<ClaveLlavero> copia) =>
        _claves is null || !copia.SequenceEqual(_claves);

    private FileStream TomarCandado()
    {
        var directorio = Path.GetDirectoryName(_ruta);
        if (!string.IsNullOrEmpty(directorio))
            Directory.CreateDirectory(directorio);

        var inicio = _reloj.GetTimestamp();
        while (true)
        {
            try
            {
                return new FileStream(_ruta + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (_reloj.GetElapsedTime(inicio) < EsperaMaximaCandado)
            {
                Thread.Sleep(25);
            }
        }
    }

    private List<ClaveLlavero> Refrescar()
    {
        var info = new FileInfo(_ruta);
        var sello = (info.Exists, info.Exists ? info.LastWriteTimeUtc : default, info.Exists ? info.Length : 0L);
        if (_claves is not null && sello == _sello)
            return _claves;

        return LeerDeDisco();
    }

    private List<ClaveLlavero> LeerDeDisco() => LeerDeDisco(out _);

    private List<ClaveLlavero> LeerDeDisco(out string? versionIlegible)
    {
        versionIlegible = null;
        var info = new FileInfo(_ruta);
        _sello = (info.Exists, info.Exists ? info.LastWriteTimeUtc : default, info.Exists ? info.Length : 0L);

        byte[]? contenido = null;
        try
        {
            // Conservar los bytes de la misma lectura. El texto decodificado puede perder el BOM o sustituir bytes inválidos.
            contenido = File.ReadAllBytes(_ruta);
            using var lector = new StreamReader(new MemoryStream(contenido));
            var fichero = JsonSerializer.Deserialize<FicheroLlavero>(lector.ReadToEnd(), OpcionesJson);
            if (fichero is null || fichero.Version != 1 || fichero.Claves is null
                || fichero.Claves.Any(c => c is null || c.Kid is null || c.SpkiBase64 is null || c.PrivadaProtegida is null
                                           || !FormatoTokenCredencial.EsKidValido(c.Kid))
                || fichero.Claves.Count(c => c.Activa) > 1
                || fichero.Claves.Select(c => c.Kid).Distinct().Count() != fichero.Claves.Count
                || !IntegridadValida(fichero))
                throw new InvalidOperationException("El llavero de credenciales de acceso tiene un contenido no válido.");

            return _claves = fichero.Claves;
        }
        catch (Exception ex) when (contenido is null && !info.Exists && ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Exists también devuelve false ante errores de acceso. Solo la ausencia permite partir de cero.
            return _claves = [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException
                                       or CryptographicException or FormatException)
        {
            _claves = null;
            if (contenido is not null)
                versionIlegible = Convert.ToHexStringLower(SHA256.HashData(contenido));
            if (_selloAvisado != _sello) // un aviso por versión ilegible del fichero, no uno por cada lectura de QR
            {
                _selloAvisado = _sello;
                _registrador?.LogError(
                    "El llavero de credenciales de acceso no se puede leer: toda verificación se deniega y no se firma hasta repararlo. {Diagnostico}",
                    DiagnosticoExcepcion.Describir(ex));
            }
            throw ex is InvalidOperationException
                ? ex
                : new InvalidOperationException("El llavero de credenciales de acceso no se puede leer.", ex);
        }
    }

    /// <summary>
    /// Resumen de lo que decide en quién se confía (kid, estado, pública y fecha). Se guarda protegido por Data Protection:
    /// quien solo pueda escribir el JSON no puede colar una pública ajena sin que la carga lo detecte (fallo cerrado).
    /// </summary>
    private static string ResumenDe(IEnumerable<ClaveLlavero> claves) =>
        Convert.ToBase64String(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join('\n',
            claves.OrderBy(c => c.Kid, StringComparer.Ordinal).Select(c =>
                $"{c.Kid}|{c.Activa}|{c.SpkiBase64}|{c.MaxFechaFirmada?.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture)}")))));

    private bool IntegridadValida(FicheroLlavero fichero) =>
        fichero.Integridad is not null
        && CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(_protector.Unprotect(fichero.Integridad)),
            System.Text.Encoding.UTF8.GetBytes(ResumenDe(fichero.Claves)));

    private void Guardar(List<ClaveLlavero> claves)
    {
        var temporal = _ruta + "." + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)) + ".tmp";
        try
        {
            using (var salida = new FileStream(temporal, FileMode.CreateNew, FileAccess.Write))
            {
                salida.Write(System.Text.Encoding.UTF8.GetBytes(
                    JsonSerializer.Serialize(new FicheroLlavero(1, claves, _protector.Protect(ResumenDe(claves))), OpcionesJson)));
                salida.Flush(flushToDisk: true); // sin esto un corte de luz podría dejar el fichero vacío o con la versión anterior
            }

            File.Move(temporal, _ruta, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporal); } catch (IOException) { }
            throw;
        }

        _claves = claves;
        var info = new FileInfo(_ruta);
        _sello = (true, info.LastWriteTimeUtc, info.Length);
        _selloAsegurado = null;
        AsegurarNombre();
    }

    /// <summary>
    /// Vuelca a disco el nombre del fichero: el cambio de nombre publica el llavero, pero una caída del servidor podría devolver el
    /// anterior. Con el cerrojo de fichero tomado y una vez por versión del fichero, la haya escrito quien la haya escrito: así, quien
    /// firma o repite una rotación sobre lo que otro no llegó a asegurar lo asegura antes de darlo por bueno.
    /// </summary>
    private void AsegurarNombre()
    {
        if (_selloAsegurado == _sello)
            return;

        bool volcada;
        try
        {
            volcada = VolcarCarpeta(Path.GetDirectoryName(Path.GetFullPath(_ruta))!);
        }
        catch (IOException ex)
        {
            throw new LlaveroSinAsegurarException(ex);
        }

        _selloAsegurado = _sello;
        if (volcada || _avisadoSinVolcado || !OperatingSystem.IsLinux())
            return;
        _avisadoSinVolcado = true;
        _registrador?.LogWarning(
            "El sistema de archivos del llavero de credenciales de acceso no permite volcar carpetas a disco: una caída del servidor podría devolver la versión anterior del llavero.");
    }
}
