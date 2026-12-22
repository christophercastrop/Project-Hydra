using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Comunicaciones;

/// <summary>Lo que se sabe del envío en cuanto el proveedor lo acepta. No cambia entre un intento de registro y otro.</summary>
/// <param name="Proveedor">Nombre del proveedor para las trazas.</param>
/// <param name="AceptadoEnUtc">Se toma al volver el proveedor, antes de almacenar adjuntos: es la fecha del mensaje.</param>
/// <param name="AutorizadoPor">La identidad del circuito al empezar el Command, con la que se autorizó el envío.</param>
/// <param name="Canal">El canal por el que salió, que no siempre es el de la conversación.</param>
/// <param name="MensajeExternoId">El identificador del proveedor que se guarda en el mensaje, si se guarda alguno.</param>
internal sealed record EnvioAceptado(
    string Proveedor, DateTime AceptadoEnUtc, ActorAuditoria AutorizadoPor, CanalConversacion Canal, string? MensajeExternoId);

/// <param name="MensajeId">El mismo en todos los intentos: uno que se confirma tarde y el siguiente no pueden dejar dos mensajes.</param>
/// <param name="AceptadoEnUtc">La fecha del mensaje, también la misma en todos.</param>
/// <param name="SoloElMensaje">
/// Último recurso tras varios choques seguidos: se guarda sin comparar la versión, así que no puede guardarse nada que
/// dependa del resto de la conversación.
/// </param>
/// <param name="Tope">El plazo del registro, no el de la pantalla.</param>
internal sealed record IntentoDeRegistro(Guid MensajeId, DateTime AceptadoEnUtc, bool SoloElMensaje, CancellationToken Tope);

internal enum ResultadoRegistro
{
    Consta,

    /// <summary>Confirmado: la base rechazó todos los intentos y el mensaje no está en ella.</summary>
    NoConsta,

    /// <summary>No se sabe, o no se debe comprobar: lo que dependa del mensaje (sus archivos) se conserva.</summary>
    Incierto
}

/// <summary>
/// Deja constancia en la conversación de un mensaje que el proveedor (Microsoft 365 o WhatsApp) ya ha aceptado. El envío no
/// se puede deshacer, así que registrarlo no depende de que la persona siga en la pantalla, y nada de lo que falle aquí sale
/// como error ni como excepción: invitaría a repetir el envío.
///
/// <para>
/// Si el guardado falla (otra persona guardó la conversación entre medias, o la base no responde), suelta lo local, relee la
/// conversación y, si el mensaje no consta, lo vuelve a añadir sobre lo guardado con el mismo identificador. Los
/// <see cref="MaximoIntentos"/> primeros intentos comparan la versión de la conversación aunque su fila no cambie, para que
/// lo que se calcula a partir de ella (el participante de una migración) sea de lo guardado. Si el último de ellos también
/// choca, uno más guarda solo el mensaje, sin compararla ni escribir su fila: que el mensaje conste manda sobre lo accesorio.
/// Cuando no se consigue queda una traza para reconciliarlo a mano, sin datos personales.
/// </para>
///
/// <para>
/// No vuelve a pasar <see cref="PuertaEnvioConversacion"/>: el envío ya se autorizó. Tampoco amplía nada: lee con el filtro de
/// Tenant y la RLS del propio circuito, solo escribe en la misma conversación del mismo Tenant propietario, y solo mientras el
/// circuito siga con la identidad que autorizó el envío. Con otra, aunque sea del mismo Tenant propietario, no escribe.
/// </para>
/// </summary>
internal sealed class RegistroEnvioAceptado(
    IConversacionRepository repositorio, IComunicacionesQueryContext comunicaciones, IUnitOfWork unitOfWork,
    IDescarteCambiosPendientes descarteCambios, IActorAuditoria actorAuditoria, ILogger logger)
{
    /// <summary>Los que comparan la versión de la conversación.</summary>
    public const int MaximoIntentos = 3;

    /// <summary>
    /// Para todos los intentos juntos. La base tiene además sus propios reintentos con espera
    /// (<c>EnableRetryOnFailure</c>), que sin este tope se multiplicarían por los de aquí y retendrían el circuito minutos.
    /// </summary>
    public static readonly TimeSpan Tope = TimeSpan.FromSeconds(30);

    /// <summary>Para la última comprobación, que se hace también con <see cref="Tope"/> agotado.</summary>
    private static readonly TimeSpan TopeDeLaUltimaComprobacion = TimeSpan.FromSeconds(5);

    /// <param name="anadirMensaje">
    /// Añade el mensaje a la conversación que recibe, con el identificador y la fecha del intento. Se ejecuta una vez por
    /// intento, sobre la conversación recién leída, así que no puede tener efectos fuera de ella.
    /// </param>
    /// <param name="tope">Solo para pruebas: por defecto, <see cref="Tope"/>.</param>
    public async Task<ResultadoRegistro> RegistrarAsync(
        Conversacion conversacion, EnvioAceptado envio, Func<Conversacion, IntentoDeRegistro, Task> anadirMensaje, TimeSpan? tope = null)
    {
        var conversacionId = conversacion.Id;
        var tenantPropietarioId = conversacion.TenantId;
        var mensajeId = IdentificadorEntidad.Nuevo();
        // Por el identificador local consta aunque una vinculación lo haya llevado a otra conversación. Por el del proveedor,
        // solo si es este mismo envío: otro mensaje del Tenant con ese identificador no dice que este conste.
        var elMensaje = comunicaciones.Mensajes.AsNoTracking().Where(m => m.TenantId == tenantPropietarioId &&
            (m.Id == mensajeId ||
             (envio.MensajeExternoId != null && m.MensajeExternoId == envio.MensajeExternoId && m.ConversacionId == conversacionId &&
              m.Canal == envio.Canal && m.Direccion == DireccionMensaje.Saliente)));

        using var reloj = new CancellationTokenSource(tope ?? Tope);
        Exception? fallo = null;
        var guardadoIncierto = false;

        // Los intentos van seguidos: ante un corte, la espera la ponen los reintentos de la base, dentro del tope.
        for (var intento = 1; intento <= MaximoIntentos + 1 && !reloj.IsCancellationRequested; intento++)
        {
            var soloElMensaje = intento > MaximoIntentos;
            if (soloElMensaje && fallo is not DbUpdateConcurrencyException)
                break;

            var guardando = false;
            try
            {
                if (!await SigueLaIdentidadAsync(envio))
                    return IdentidadCambiada(envio, conversacionId);

                var destino = conversacion;
                if (intento > 1)
                {
                    if (await elMensaje.AnyAsync(reloj.Token))
                        return await ConstaAsync(elMensaje, envio, conversacionId, reloj.Token);

                    var releida = await repositorio.ObtenerPorIdAsync(conversacionId, reloj.Token);
                    // Sin conversación en este Tenant no hay dónde escribir, y repetir no lo cambia. Tampoco se ve desde aquí si
                    // el mensaje llegó a guardarse.
                    if (releida is null || releida.TenantId != tenantPropietarioId)
                    {
                        guardadoIncierto = true;
                        break;
                    }

                    // Un intento anterior puede confirmarse entre la comprobación de arriba y esta lectura.
                    if (releida.Mensajes.Any(m => m.Id == mensajeId))
                        return await ConstaAsync(elMensaje, envio, conversacionId, reloj.Token);
                    destino = releida;
                }

                await anadirMensaje(destino, new IntentoDeRegistro(mensajeId, envio.AceptadoEnUtc, soloElMensaje, reloj.Token));
                if (soloElMensaje)
                    repositorio.GuardarSoloLoAnadido(destino);
                else
                    repositorio.ExigirMismaVersionAlGuardar(destino);

                // Pegada al guardado: lo anterior incluye lecturas durante las que el circuito puede cambiar de cuenta.
                if (!await SigueLaIdentidadAsync(envio))
                    return IdentidadCambiada(envio, conversacionId);

                guardando = true;
                await unitOfWork.SaveChangesAsync(reloj.Token);

                if (soloElMensaje)
                    logger.LogWarning(
                        "El mensaje enviado por {Canal} consta en la conversación {ConversacionId}, pero otros cambios seguidos en ella solo dejaron guardar el mensaje: ni la fecha del último mensaje ni quién es su destinatario se actualizaron.",
                        envio.Proveedor, conversacionId);
                return await ConstaAsync(elMensaje, envio, conversacionId, reloj.Token);
            }
#pragma warning disable CA1031 // El mensaje ya salió: ningún fallo de su registro puede llegar a quien lo envió.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                // Una colisión de clave puede ser este mismo mensaje, que un intento anterior confirmó tarde: lo encuentra la
                // comprobación de la vuelta siguiente, o la última.
                fallo = ex;
                guardadoIncierto |= guardando && !LaBaseLoRechazo(ex);
                Soltar();
            }
        }

        // El último intento también puede haberse confirmado antes de fallar.
        using var plazo = new CancellationTokenSource(TopeDeLaUltimaComprobacion);
        var consta = await ComprobarAlTerminarAsync(elMensaje, envio, plazo.Token);
        if (consta == true)
            return await ConstaAsync(elMensaje, envio, conversacionId, plazo.Token);

        logger.LogError(
            "El mensaje se envió por {Canal} pero no se pudo registrar localmente en la conversación {ConversacionId}. Requiere reconciliación manual. {Diagnostico}",
            envio.Proveedor, conversacionId, fallo is null ? null : DiagnosticoExcepcion.Describir(fallo));
        return consta == false && !guardadoIncierto ? ResultadoRegistro.NoConsta : ResultadoRegistro.Incierto;
    }

    /// <summary>
    /// ¿Sigue el circuito con la identidad que autorizó el envío? Compara quién es y por qué vía accede. No compara el Encargo
    /// de administración: es el techo del rol, se resuelve de nuevo durante el Command y no cambia de quién es la escritura.
    /// </summary>
    public async Task<bool> SigueLaIdentidadAsync(EnvioAceptado envio)
    {
        var actual = await actorAuditoria.ObtenerAsync();
        return (actual with { EncargoAdministracionId = null }) == (envio.AutorizadoPor with { EncargoAdministracionId = null });
    }

    private ResultadoRegistro IdentidadCambiada(EnvioAceptado envio, Guid conversacionId)
    {
        Soltar();
        logger.LogError(
            "El mensaje se envió por {Canal} pero no se registró en la conversación {ConversacionId}: el circuito ya no tiene la identidad que autorizó el envío. Requiere reconciliación manual.",
            envio.Proveedor, conversacionId);
        return ResultadoRegistro.Incierto;
    }

    /// <summary>
    /// Vincular la conversación a otra mueve los mensajes que hubiera; si este llegó después, se queda donde casi nadie lo
    /// verá. No siempre choca el guardado: vincular una conversación que ya estaba Cerrada no la modifica. El mensaje ya
    /// consta, así que un fallo de esta lectura solo se traza.
    /// </summary>
    private async Task<ResultadoRegistro> ConstaAsync(
        IQueryable<Mensaje> elMensaje, EnvioAceptado envio, Guid conversacionId, CancellationToken cancellationToken)
    {
        try
        {
            if (await repositorio.ObtenerAnclaGuardadaAsync(conversacionId, cancellationToken) is { Absorbida: true }
                && await elMensaje.AnyAsync(m => m.ConversacionId == conversacionId, cancellationToken))
                logger.LogWarning(
                    "El mensaje enviado por {Canal} consta en la conversación {ConversacionId}, que se vinculó a otra mientras salía. Requiere revisión manual.",
                    envio.Proveedor, conversacionId);
        }
#pragma warning disable CA1031 // El mensaje ya consta: que falle una comprobación no puede hacer que se registre otra vez.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            logger.LogWarning(
                "El mensaje enviado por {Canal} consta, pero no se pudo comprobar si la conversación {ConversacionId} fue absorbida por otra mientras salía. {Diagnostico}",
                envio.Proveedor, conversacionId, DiagnosticoExcepcion.Describir(ex));
        }

        return ResultadoRegistro.Consta;
    }

    /// <summary>Null si no se pudo comprobar.</summary>
    private async Task<bool?> ComprobarAlTerminarAsync(IQueryable<Mensaje> elMensaje, EnvioAceptado envio, CancellationToken cancellationToken)
    {
        try
        {
            return await SigueLaIdentidadAsync(envio) ? await elMensaje.AnyAsync(cancellationToken) : null;
        }
#pragma warning disable CA1031 // El mensaje ya salió: ningún fallo de su registro puede llegar a quien lo envió.
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    /// <summary>
    /// La base contestó que no y deshizo el guardado: un choque de versión o una restricción incumplida (clase 23). Cualquier
    /// otro fallo, como un corte o un plazo agotado, puede llegar con el guardado ya confirmado, o confirmarse después.
    /// </summary>
    private static bool LaBaseLoRechazo(Exception excepcion) =>
        excepcion is DbUpdateConcurrencyException
        || (excepcion is DbUpdateException { InnerException: DbException { SqlState: { } estado } }
            && estado.StartsWith("23", StringComparison.Ordinal));

    private void Soltar()
    {
        try
        {
            descarteCambios.DescartarCambiosPendientes();
        }
        catch (ObjectDisposedException)
        {
            // El circuito se cerró y con él su contexto: ya no queda nada pendiente que pueda guardarse.
        }
    }
}
