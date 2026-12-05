namespace CaeManager.Application.Inbound.CredencialesAcceso;

/// <summary>
/// Firma y verifica el token (QR) de la credencial de acceso físico de Inbound (AF-03, decisión D-8). Asimétrica a
/// propósito: el lector sin conexión verifica con la clave pública y no puede fabricar credenciales.
///
/// Formato <c>v1.kid.credencialId.serie.centros.firma</c>: <c>centros</c> es una lista separada por comas de
/// <c>centroId:fechaMáxima</c> (<c>yyyyMMdd</c>) y la firma es ECDSA P-256 con SHA-256 en formato r‖s (IEEE P1363, el
/// que acepta WebCrypto) sobre todo lo anterior a ella. Sin ningún dato personal ni de requisitos: la identidad y el
/// veredicto se resuelven en servidor.
///
/// Fallo cerrado: <see cref="Verificar"/> devuelve <c>null</c> ante cualquier defecto y quien llama no puede
/// distinguir cuál (alterado, otra clave, <c>kid</c> desconocido, mal formado), de modo que el motivo nunca llega al
/// lector. La serie vigente y la fecha máxima se contrastan después con <see cref="CredencialVerificada.Admite"/> (y, solo
/// para la salida de DI-4, con <see cref="CredencialVerificada.CaducadoEn"/>).
/// </summary>
public interface IFirmanteCredencialAcceso
{
    /// <summary>
    /// Un token por cada grupo de hasta <c>MaxCentrosPorToken</c> Centros; si caben todos, uno solo; por encima del tope,
    /// un token por Centro (D-8).
    /// </summary>
    IReadOnlyList<string> Firmar(CredencialParaFirmar credencial);

    /// <summary>La credencial si la firma es válida con una clave vigente (activa o anterior); <c>null</c> en otro caso.</summary>
    CredencialVerificada? Verificar(string? token);

    /// <summary>Claves públicas con las que verificar hoy (SPKI en base64), para la instantánea de AF-12.</summary>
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
    /// ya activo no hace nada (idempotente); si ese <c>kid</c> sigue en el llavero pero ya no es el activo, lanza
    /// <see cref="RotacionDeClaveSustituidaException"/>. Límite aceptado: esto solo ocurre mientras el <c>kid</c> relevado siga
    /// en el fichero; una rotación ordinaria posterior borra la clave retirada que nunca firmó, y entonces el reintento no lo
    /// encuentra y vuelve a rotar (cierre: almacén transaccional del llavero, incremento propio). Un llavero ilegible lanza
    /// <see cref="InvalidOperationException"/>: la ordinaria no lo regenera.
    /// </summary>
    void Rotar(string? kidNuevo = null);

    /// <summary>
    /// Retira todas las claves y crea una nueva: ningún token emitido hasta ahora vuelve a verificar, tampoco para la
    /// salida de DI-4. Sustituye el llavero aunque sea ilegible. Con <paramref name="kidNuevo"/> ya como única clave no hace
    /// nada; si ese <c>kid</c> sigue en un llavero legible pero ya no es la única clave activa, lanza
    /// <see cref="RotacionDeClaveSustituidaException"/> en vez de volver a vaciarlo. Límite aceptado: solo mientras el
    /// <c>kid</c> siga en el fichero; una emergencia posterior las borra todas, y entonces el reintento no lo encuentra y
    /// vuelve a vaciar el llavero (cierre: almacén transaccional del llavero, incremento propio).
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

public sealed record CentroConFechaMaxima(Guid CentroId, DateOnly FechaMaxima);

public sealed record CredencialParaFirmar(Guid CredencialId, int Serie, IReadOnlyList<CentroConFechaMaxima> Centros);

public sealed record ClavePublicaCredencial(string Kid, string SpkiBase64, bool Activa);

/// <summary>Contenido de un token cuya firma ya se ha comprobado. No dice nada de la persona.</summary>
public sealed record CredencialVerificada(
    string Kid, Guid CredencialId, int Serie, IReadOnlyList<CentroConFechaMaxima> Centros)
{
    /// <summary>
    /// <c>true</c> solo si la serie es la vigente de la credencial y el token cubre ese Centro con una fecha máxima que
    /// no ha vencido. Una serie distinta (antigua o inventada) o un Centro ausente nunca se admiten.
    /// </summary>
    public bool Admite(Guid centroId, DateOnly hoy, int serieVigente) =>
        Serie == serieVigente
        && Centros.Any(c => c.CentroId == centroId && hoy <= c.FechaMaxima);

    /// <summary>
    /// <c>true</c> solo si lo único que le falta para <see cref="Admite"/> es la fecha: la serie es la vigente, el token cubre
    /// ese Centro y todas sus fechas máximas para él han vencido. Lo usa solo la salida de DI-4 (opción A). Una serie distinta
    /// o un Centro ausente siguen sin admitirse por ninguna vía. Límite: el token tiene que seguir verificando. Una clave
    /// retirada por una rotación ordinaria verifica 30 días después de la mayor fecha máxima que firmó
    /// (<see cref="ConservacionClaveFirmaCredencial"/>, DECISION_LOG 2026-11-25) y desde entonces su token caducado responde como
    /// un <c>kid</c> desconocido; tras una rotación de emergencia, desde el primer momento. Lo mismo si la credencial pasa a Caducada
    /// (<c>CredencialAcceso.Caducar</c>, hoy también sin llamador): solo se admite la Emitida.
    /// </summary>
    public bool CaducadoEn(Guid centroId, DateOnly hoy, int serieVigente) =>
        Serie == serieVigente
        && Centros.Any(c => c.CentroId == centroId)
        && Centros.Where(c => c.CentroId == centroId).All(c => hoy > c.FechaMaxima);
}
