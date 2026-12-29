namespace CaeManager.Application.Inbound.CredencialesAcceso;

/// <summary>
/// Firma y verifica el token (QR) de la credencial de acceso físico de Inbound (AF-03, decisión D-8). Asimétrica a
/// propósito: quien solo tiene la clave pública verifica y no puede fabricar credenciales.
///
/// Firma y fecha máxima no bastan para dejar entrar. La fecha llega hasta el fin del contrato, con un máximo de un año
/// (DECISION_LOG 2026-12-24, punto 1), y lo que corta antes (revocación, serie, contrato, participación, asignación, Centro o
/// documento de identidad) solo lo sabe el servidor. Un lector sin conexión, que hoy no existe, no puede fiarse solo de la
/// fecha del código: necesita su propia regla estricta.
///
/// Formato <c>v1.kid.credencialId.serie.centros.firma</c>: <c>centros</c> es una lista separada por comas de
/// <c>centroId:fechaMáxima</c> (<c>yyyyMMdd</c>) y la firma es ECDSA P-256 con SHA-256 en formato r‖s (IEEE P1363, el
/// que acepta WebCrypto) sobre todo lo anterior a ella. Sin ningún dato personal ni de requisitos: la identidad y el
/// veredicto se resuelven en servidor.
///
/// Fallo cerrado: <see cref="Verificar"/> devuelve <c>null</c> ante cualquier defecto y quien llama no puede
/// distinguir cuál (alterado, otra clave, <c>kid</c> desconocido, mal formado), de modo que el motivo nunca llega al
/// lector. La serie vigente y la fecha máxima se contrastan después con <see cref="CredencialVerificada.Admite"/> (y, solo
/// para la salida sobre una entrada abierta, con <see cref="CredencialVerificada.Cubre"/>).
/// </summary>
public interface IFirmanteCredencialAcceso
{
    /// <summary>
    /// Un token por cada grupo de hasta <c>MaxCentrosPorToken</c> Centros, tres como mucho; si caben todos, uno solo; por
    /// encima del tope, un token por Centro (D-8). Si el llavero no se puede asegurar en disco lanza
    /// <see cref="LlaveroSinAsegurarException"/> y no sale ningún token.
    /// </summary>
    IReadOnlyList<string> Firmar(CredencialParaFirmar credencial);

    /// <summary>La credencial si la firma es válida con una clave vigente (activa o anterior); <c>null</c> en otro caso.</summary>
    CredencialVerificada? Verificar(string? token);

    /// <summary>Claves públicas con las que verificar hoy (SPKI en base64), para la instantánea de AF-12. Verificar no es autorizar.</summary>
    IReadOnlyList<ClavePublicaCredencial> ClavesPublicasVigentes();
}

/// <summary>
/// Rotación del llavero. La de emergencia invalida todos los tokens emitidos hasta ese momento. La invoca solo
/// <c>RotarClaveFirmaCredencialesCommand</c> (O0-2), que exige la autoridad del Actor de Plataforma TALVEG y deja la fila de
/// auditoría de plataforma.
/// </summary>
public interface IAdministradorLlaveroCredencialAcceso
{
    /// <summary>
    /// Un <c>kid</c> nuevo, aleatorio, para pasarlo a <see cref="Rotar"/> o <see cref="RotarDeEmergencia"/>: así la
    /// auditoría lo nombra antes de rotar, y repetir la rotación con el mismo <c>kid</c> (un reintento de la transacción)
    /// no rota dos veces mientras ese <c>kid</c> siga en el fichero del llavero (límites en <see cref="Rotar"/> y
    /// <see cref="RotarDeEmergencia"/>).
    /// </summary>
    string NuevoKid();

    /// <summary>
    /// Nace una activa nueva y la activa pasa a retirada (solo verifica). Una clave retirada verifica hasta
    /// <see cref="ConservacionClaveFirmaCredencial.VerificaHasta"/> (30 días después de la última fecha máxima que firmó)
    /// y desde el día siguiente deja de verificar; la rotación siguiente la borra del llavero. Con <paramref name="kidNuevo"/>
    /// ya activo solo lo asegura en disco si faltaba (idempotente); si ese <c>kid</c> sigue en el llavero pero ya no es el activo, lanza
    /// <see cref="RotacionDeClaveSustituidaException"/>. Límite aceptado: esto solo ocurre mientras el <c>kid</c> relevado siga
    /// en el fichero; una rotación ordinaria posterior borra la clave retirada que nunca firmó, y entonces el reintento no lo
    /// encuentra y vuelve a rotar (cierre: almacén transaccional del llavero, incremento propio). Un llavero ilegible lanza
    /// <see cref="InvalidOperationException"/>: la ordinaria no lo regenera. Si lanza <see cref="LlaveroSinAsegurarException"/>,
    /// la rotación ya está publicada.
    /// </summary>
    void Rotar(string? kidNuevo = null);

    /// <summary>
    /// Retira todas las claves y crea una nueva: ningún token emitido hasta ahora vuelve a verificar, tampoco para la
    /// salida de DI-4. Sustituye el llavero aunque sea ilegible. Con <paramref name="kidNuevo"/> ya como única clave solo
    /// lo asegura en disco si faltaba; si ese <c>kid</c> sigue en un llavero legible pero ya no es la única clave activa, lanza
    /// <see cref="RotacionDeClaveSustituidaException"/> en vez de volver a vaciarlo. Límite aceptado: solo mientras el
    /// <c>kid</c> siga en el fichero; una emergencia posterior las borra todas, y entonces el reintento no lo encuentra y
    /// vuelve a vaciar el llavero (cierre: almacén transaccional del llavero, incremento propio). Si lanza
    /// <see cref="LlaveroSinAsegurarException"/>, la rotación ya está publicada.
    /// </summary>
    void RotarDeEmergencia(string? kidNuevo = null);
}

/// <summary>
/// La rotación con este <c>kid</c> ya ocurrió (en un intento anterior de la misma transacción) y otra rotación posterior la
/// ha sustituido: el <c>kid</c> sigue en el llavero, pero ya no es el activo. No es un llavero ilegible: no se vuelve a
/// rotar, porque eso desharía la rotación posterior. Solo se lanza mientras el <c>kid</c> siga en el fichero; si una
/// rotación posterior ya lo borró, el reintento no lo reconoce y vuelve a rotar.
/// </summary>
public sealed class RotacionDeClaveSustituidaException(string kid)
    : InvalidOperationException($"La rotación con el kid {kid} ya ocurrió y otra rotación posterior la sustituyó.")
{
    public string Kid { get; } = kid;
}

/// <summary>
/// El llavero nuevo ya está publicado y vale para todos los procesos, pero no se pudo asegurar en disco: una caída del servidor
/// podría devolver el anterior. No es un llavero ilegible ni un cambio que no se hiciera.
/// </summary>
public sealed class LlaveroSinAsegurarException(IOException causa)
    : IOException("El llavero de credenciales de acceso se guardó, pero no se pudo asegurar en disco.", causa);

public sealed record CentroConFechaMaxima(Guid CentroId, DateOnly FechaMaxima);

public sealed record CredencialParaFirmar(Guid CredencialId, int Serie, IReadOnlyList<CentroConFechaMaxima> Centros);

public sealed record ClavePublicaCredencial(string Kid, string SpkiBase64, bool Activa);

/// <summary>Contenido de un token cuya firma ya se ha comprobado. No dice nada de la persona.</summary>
public sealed record CredencialVerificada(
    string Kid, Guid CredencialId, int Serie, IReadOnlyList<CentroConFechaMaxima> Centros)
{
    /// <summary>
    /// <c>true</c> solo si la serie es la vigente de la credencial y el token cubre ese Centro con una fecha máxima que
    /// no ha vencido. Una serie distinta (antigua o inventada) o un Centro ausente nunca se admiten. Es condición necesaria,
    /// no suficiente: la fecha máxima puede quedar a un año, y quien llama comprueba además la credencial y la aptitud de hoy.
    /// </summary>
    public bool Admite(Guid centroId, DateOnly hoy, int serieVigente) =>
        Serie == serieVigente
        && Centros.Any(c => c.CentroId == centroId && hoy <= c.FechaMaxima);

    /// <summary>
    /// <c>true</c> si el token cubre ese Centro, con cualquier serie y cualquier fecha máxima. Lo usa solo la salida de quien
    /// tiene una entrada abierta (D-4, DI-4 y la decisión del 2026-11-25), que además exige la entrada abierta de esa misma
    /// credencial en el Centro. Un Centro ausente no se admite por ninguna vía. Límite: el token tiene que seguir verificando.
    /// Una clave retirada por una rotación ordinaria verifica 30 días después de la mayor fecha máxima que firmó
    /// (<see cref="ConservacionClaveFirmaCredencial"/>, DECISION_LOG 2026-11-25) y desde entonces su token responde como un
    /// <c>kid</c> desconocido; tras una rotación de emergencia (O0-2), desde el primer momento: esta salida no reabre lo que la
    /// emergencia cierra.
    /// </summary>
    public bool Cubre(Guid centroId) => Centros.Any(c => c.CentroId == centroId);
}
