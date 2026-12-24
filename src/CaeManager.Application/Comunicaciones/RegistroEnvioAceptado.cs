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
/// <param name="TenantPropietarioId">El de la conversación en la que se autorizó: solo se escribe y se almacena en él.</param>
/// <param name="Canal">El canal por el que salió, que no siempre es el de la conversación.</param>
/// <param name="MensajeExternoId">El identificador del proveedor que se guarda en el mensaje, si se guarda alguno.</param>
internal sealed record EnvioAceptado(
    string Proveedor, DateTime AceptadoEnUtc, ActorAuditoria AutorizadoPor, Guid TenantPropietarioId, CanalConversacion Canal,
    string? MensajeExternoId);

/// <param name="MensajeId">El mismo en todos los intentos: uno que se confirma tarde y el siguiente no pueden dejar dos mensajes.</param>
/// <param name="AceptadoEnUtc">La fecha del mensaje, también la misma en todos.</param>
/// <param name="SoloElMensaje">
/// Último recurso cuando el último intento que compara la versión choca: se guarda sin compararla, así que no puede guardarse
/// nada que dependa del resto de la conversación.
/// </param>
/// <param name="Tope">El plazo del registro, no el de la pantalla.</param>
internal sealed record IntentoDeRegistro(Guid MensajeId, DateTime AceptadoEnUtc, bool SoloElMensaje, CancellationToken Tope);

/// <summary>Dónde se añade el mensaje en un intento.</summary>
/// <param name="EsNueva">
/// Se crea con él: todavía no tiene fila, así que no hay versión que comparar, y si el registro no llega a constar tampoco existe.
/// </param>
internal sealed record DestinoDelRegistro(Conversacion Conversacion, bool EsNueva);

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
/// como error ni como excepción: invitaría a repetir el envío. Tampoco que el circuito se haya cerrado y con él su contexto.
///
/// <para>
/// Si el guardado falla (otra persona guardó la conversación entre medias, o la base no responde), suelta lo local, relee la
/// conversación y, si el mensaje no consta, lo vuelve a añadir sobre lo guardado con el mismo identificador. Los
/// <see cref="MaximoIntentos"/> primeros intentos comparan la versión de la conversación, para que
/// lo que se calcula a partir de ella (el participante de una migración) sea de lo guardado. Si el último de ellos también
/// choca, uno más guarda solo el mensaje, sin compararla: que el mensaje conste manda sobre lo accesorio. Ese intento bloquea
/// antes la conversación, en una transacción. Si el mensaje salió de ella, escribe aunque entre medias haya cambiado de titular o
/// se haya cerrado, como los anteriores: el mensaje es de ese hilo. Si el proveedor lo agrupó en una, solo si sigue siendo de
/// quien envía. Todos los intentos renuevan su versión: quien la cargó antes de que constara el mensaje choca al guardarla, y lo
/// que decidió sin conocerlo no prospera.
/// Si entre medias otra persona vinculó a otra la conversación de la que salió, el intento siguiente escribe donde están ahora sus
/// mensajes (<see cref="DestinoDeVinculacion"/>), con todo lo que lleva; si no se puede determinar, en la suya, y queda una traza.
/// Si en el último de los que comparan no se puede cargar esa otra, o en el que bloquea no se puede averiguar cuál es, bloquearla o
/// cargarla, queda un intento, en una transacción nueva, que escribe en la suya. Comparte <see cref="Tope"/> con los demás: si lo
/// agotan antes, no se ejecuta.
/// Con él guardado, la fecha del último mensaje de la conversación se adelanta aparte, sin tocar nada más de ella.
/// Cuando no se consigue queda una traza para reconciliarlo a mano, sin datos personales.
/// </para>
///
/// <para>
/// No vuelve a pasar <see cref="PuertaEnvioConversacion"/>: el envío ya se autorizó. Tampoco amplía nada: lee con el filtro de
/// Tenant y la RLS del propio circuito y solo escribe en la misma conversación del mismo Tenant propietario, en la que se quedó con
/// sus mensajes si conserva su titular o, si el mensaje no salió de ninguna, en la que admita quien lo envía, que la vuelve a
/// comprobar en cada intento. Justo antes de cada guardado comprueba que el circuito siga con la identidad que autorizó el
/// envío: con otra, aunque sea del mismo Tenant propietario, no lo empieza.
/// </para>
///
/// <para>
/// Límite: como en cualquier otro Command, la auditoría y la RLS resuelven la identidad del circuito dentro de cada guardado,
/// después de la comprobación de aquí. Un cambio justo entonces no se evita, y ese guardado puede hacerse con la otra
/// identidad. Se vuelve a comparar al terminar y, si sigue siendo otra, queda una traza.
/// </para>
/// </summary>
internal sealed class RegistroEnvioAceptado(
    IConversacionRepository repositorio, IComunicacionesQueryContext comunicaciones, IUnitOfWork unitOfWork,
    IDescarteCambiosPendientes descarteCambios, IActorAuditoria actorAuditoria, ITenantActual tenantActual, ILogger logger)
{
    /// <summary>Los que comparan la versión de la conversación.</summary>
    public const int MaximoIntentos = 3;

    /// <summary>
    /// Para todos los intentos juntos. La base tiene además sus propios reintentos con espera
    /// (<c>EnableRetryOnFailure</c>), que sin este tope se multiplicarían por los de aquí y retendrían el circuito minutos.
    /// </summary>
    public static readonly TimeSpan Tope = TimeSpan.FromSeconds(30);

    /// <summary>Para lo que se hace después de los intentos, también con <see cref="Tope"/> agotado.</summary>
    private static readonly TimeSpan TopeDelFinal = TimeSpan.FromSeconds(5);

    /// <summary>
    /// El intento en curso falló al averiguar a cuál se vinculó la conversación, al bloquearla o al cargarla: no llegó a guardar
    /// nada. Empieza en falso en cada uno.
    /// </summary>
    private bool _falloAlSeguirElVinculo;

    /// <param name="anadirMensaje">
    /// Añade el mensaje a la conversación que recibe, con el identificador y la fecha del intento. Se ejecuta una vez por
    /// intento, sobre la conversación recién leída, así que no puede tener efectos fuera de ella.
    /// </param>
    /// <param name="transaccion">Para el intento que no compara la versión, que bloquea la conversación antes de leerla.</param>
    /// <param name="tope">Solo para pruebas: por defecto, <see cref="Tope"/>.</param>
    public async Task<ResultadoRegistro> RegistrarAsync(
        Conversacion conversacion, EnvioAceptado envio, Func<Conversacion, IntentoDeRegistro, Task> anadirMensaje,
        ITransaccionDeComando transaccion, TimeSpan? tope = null)
    {
        async Task<DestinoDelRegistro?> BuscarAsync(int intento, CancellationToken cancellationToken)
        {
            // Vincularla renueva su versión: si pasó después de cargarla, este intento choca y no hace falta mirarlo.
            if (intento == 1)
                return new(conversacion, EsNueva: false);

            var guardada = intento > MaximoIntentos + 1
                ? null
                : await DondeRegistrarAsync(conversacion.Id, envio, intento, cancellationToken);
            var destinoId = guardada?.ConversacionId ?? conversacion.Id;
            Conversacion? destino;
            try
            {
                destino = await repositorio.ObtenerPorIdAsync(destinoId, cancellationToken);
            }
            catch (Exception) when (destinoId != conversacion.Id)
            {
                _falloAlSeguirElVinculo = true;
                throw;
            }

            if (destino is null || destino.TenantId != envio.TenantPropietarioId)
                return null;
            // Lo decidido vale para esa versión: si alguien la guardó antes de cargarla, el guardado no chocaría.
            return guardada is null || guardada.Version == destino.Version
                ? new(destino, EsNueva: false)
                : throw new DbUpdateConcurrencyException("La conversación cambió entre decidir que se escribe en ella y cargarla.");
        }

        return (await IntentarAsync(conversacion.Id, BuscarAsync, envio, anadirMensaje, transaccion, tope)).Resultado;
    }

    /// <summary>
    /// La conversación en la que consta un mensaje que salió de <paramref name="origenId"/>: ella misma, o la que se quedó con sus
    /// mensajes si se vinculó mientras salía. Null si no se sabe: se escribe en la suya.
    /// </summary>
    private async Task<ConversacionParaRegistrar?> DondeRegistrarAsync(
        Guid origenId, EnvioAceptado envio, int intento, CancellationToken cancellationToken)
    {
        var vinculacion = new DestinoDeVinculacion(repositorio, comunicaciones);
        try
        {
            var hallada = await vinculacion.BuscarAsync(origenId, envio.TenantPropietarioId, cancellationToken);
            if (intento <= MaximoIntentos)
                return hallada;

            // El que no compara la versión tiene bloqueada la de origen; la de destino también puede vincularse a otra o cambiar de
            // titular. Se bloquea y se vuelve a buscar, en el orden de la vinculación: primero la de origen y después la de destino.
            for (var vuelta = 1; hallada is not null && hallada.ConversacionId != origenId; vuelta++)
            {
                if (vuelta > DestinoDeVinculacion.MaximoVinculos
                    || !await repositorio.BloquearYRenovarVersionAsync(hallada.ConversacionId, cancellationToken))
                    return null;
                var bloqueada = hallada.ConversacionId;
                hallada = await vinculacion.BuscarAsync(origenId, envio.TenantPropietarioId, cancellationToken);
                if (hallada?.ConversacionId == bloqueada)
                    break;
            }

            return hallada;
        }
#pragma warning disable CA1031 // El mensaje ya salió: no saber si su conversación se vinculó no puede dejarlo sin registrar.
        catch (Exception) when (intento == MaximoIntentos && !cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            // El anterior también falló, y sin un choque no habrá otro. Consta en la suya, y al comprobarlo queda la traza.
            return null;
        }
        catch (Exception) when (intento > MaximoIntentos)
        {
            // Tras un error de la base, en esta transacción ya no se puede escribir: lo hace otro intento en una nueva.
            _falloAlSeguirElVinculo = true;
            throw;
        }
    }

    /// <summary>
    /// Lo mismo para un mensaje que no sale de una conversación: el hilo en el que lo agrupa el proveedor decide a cuál se suma, y
    /// entre un intento y otro puede aparecer, cerrarse o cambiar de titular. Por eso cada intento la vuelve a buscar.
    /// </summary>
    /// <param name="buscarDestino">
    /// Lee lo guardado y decide si se puede escribir en ello; si no hay conversación, agrega una nueva al repositorio. Null si no
    /// se debe escribir en la que hay: no se intenta más.
    /// </param>
    /// <returns>
    /// Con el resultado, la conversación en la que consta. Null si no se confirma que conste en ninguna, aunque el proveedor lo
    /// agrupara en una que ya existía: desde la última lectura puede haber cambiado de titular, y enlazarla la mostraría a quien
    /// no la lleva.
    /// </returns>
    /// <param name="transaccion">
    /// Para el intento que no compara la versión: comprobar de quién es el hilo y guardar el mensaje en él van con su fila
    /// bloqueada. Los demás no la necesitan: una reasignación entre medias cambia la versión que comparan, y la que llega después
    /// de cargarla antes choca con la que renuevan.
    /// </param>
    public Task<(ResultadoRegistro Resultado, Guid? ConversacionId)> RegistrarEnHiloAsync(
        Func<CancellationToken, Task<DestinoDelRegistro?>> buscarDestino, EnvioAceptado envio,
        Func<Conversacion, IntentoDeRegistro, Task> anadirMensaje, ITransaccionDeComando transaccion) =>
        IntentarAsync(
            conversacionFija: null, (_, cancellationToken) => buscarDestino(cancellationToken), envio, anadirMensaje, transaccion, tope: null);

    /// <summary>Hasta dónde llegó un intento que no falló.</summary>
    private enum Paso
    {
        Guardado,
        YaConstaba,
        SinDestino,
        OtraIdentidad
    }

    /// <param name="conversacionFija">La conversación de la que salió el mensaje; null si cada intento busca la suya.</param>
    private async Task<(ResultadoRegistro Resultado, Guid? ConversacionId)> IntentarAsync(
        Guid? conversacionFija, Func<int, CancellationToken, Task<DestinoDelRegistro?>> buscarDestino, EnvioAceptado envio,
        Func<Conversacion, IntentoDeRegistro, Task> anadirMensaje, ITransaccionDeComando transaccion, TimeSpan? tope)
    {
        var conversacionId = conversacionFija;
        var esNueva = false;
        var mensajeId = IdentificadorEntidad.Nuevo();

        // Por el identificador local consta aunque una vinculación lo haya llevado a otra conversación; con otra dirección u
        // otro canal es una colisión, no este mensaje. Por el del proveedor, solo si es este mismo envío: otro mensaje del
        // Tenant con ese identificador no dice que este conste. Se mira en la que se escribió y en la de la que salió. Se construye
        // en cada uso, dentro de su protección: con el circuito cerrado, el contexto ya está liberado y pedirle los mensajes lanza.
        IQueryable<Mensaje> ElMensaje() => comunicaciones.Mensajes.AsNoTracking().Where(m =>
            m.TenantId == envio.TenantPropietarioId && m.Canal == envio.Canal && m.Direccion == DireccionMensaje.Saliente &&
            (m.Id == mensajeId ||
             (envio.MensajeExternoId != null && m.MensajeExternoId == envio.MensajeExternoId
                 && (m.ConversacionId == conversacionId || m.ConversacionId == conversacionFija))));

        async Task<(ResultadoRegistro, Guid?)> ConstaEnAsync(Guid donde, bool soloElMensaje, CancellationToken cancellationToken) =>
            (await ConstaAsync(ElMensaje, envio, donde, soloElMensaje, cancellationToken), donde);

        using var reloj = new CancellationTokenSource(tope ?? Tope);
        Exception? fallo = null;
        var guardadoIncierto = false;
        var guardadoSoloElMensaje = false;
        var guardando = false;

        // Busca dónde escribir, añade el mensaje y lo guarda. Con la transacción, la base puede repetirlo entero.
        async Task<(Paso Paso, Guid? Donde)> DarPasoAsync(int intento, bool bloqueando, CancellationToken cancellationToken)
        {
            // Una repetición de la base: no se sabe si la vez anterior llegó a confirmarse.
            guardadoIncierto |= guardando;
            guardando = false;
            _falloAlSeguirElVinculo = false;

            if (!await SigueLaIdentidadAsync(envio))
                return (Paso.OtraIdentidad, null);

            if (intento > 1 && await DondeConstaAsync(ElMensaje, cancellationToken) is { } donde)
                return (Paso.YaConstaba, donde);

            // Se bloquea antes de leerla: así lo leído, también de qué Tenant propietario es, vale hasta confirmar. Sin exigir que
            // conserve el titular ni que siga abierta: el mensaje ya salió de este hilo y tiene que constar en él.
            if (bloqueando && conversacionFija is { } fija && !await repositorio.BloquearYRenovarVersionAsync(fija, cancellationToken))
                return (Paso.SinDestino, null);

            var destino = await buscarDestino(intento, cancellationToken);
            for (var vuelta = 1; bloqueando && conversacionFija is null && destino is { EsNueva: false }; vuelta++)
            {
                // Desde aquí y hasta confirmar, nadie más puede cambiarla de titular ni cerrarla.
                if (await repositorio.BloquearSiConservaTitularAsync(destino.Conversacion, cancellationToken))
                    break;
                if (vuelta == MaximoIntentos)
                    throw new DbUpdateConcurrencyException("La conversación cambió de titular o se cerró cada vez que se iba a escribir en ella.");
                destino = await buscarDestino(intento, cancellationToken);
            }

            if (destino is null)
                return (Paso.SinDestino, null);

            (conversacionId, esNueva) = (destino.Conversacion.Id, destino.EsNueva);
            // Un intento anterior puede confirmarse entre la comprobación de arriba y esta lectura.
            if (destino.Conversacion.Mensajes.Any(m => m.Id == mensajeId && m.Canal == envio.Canal && m.Direccion == DireccionMensaje.Saliente))
                return (Paso.YaConstaba, destino.Conversacion.Id);

            var soloElMensaje = intento > MaximoIntentos && !esNueva;
            await anadirMensaje(destino.Conversacion, new IntentoDeRegistro(mensajeId, envio.AceptadoEnUtc, soloElMensaje, cancellationToken));
            // Añadir el mensaje renueva la versión, y ese UPDATE chocaría como los anteriores: el último intento lo deshace y no
            // escribe la fila. La versión ya la renovó el bloqueo, que es lo que delata este mensaje a quien la tenga cargada.
            if (soloElMensaje)
                repositorio.GuardarSoloLoAnadido(destino.Conversacion);
            else if (!esNueva && conversacionFija is null)
                repositorio.RenovarVersionAlGuardar(destino.Conversacion);
            else if (!esNueva)
                repositorio.ExigirMismaVersionAlGuardar(destino.Conversacion);

            // Pegada al guardado: lo anterior incluye lecturas durante las que el circuito puede cambiar de cuenta.
            if (!await SigueLaIdentidadAsync(envio))
                return (Paso.OtraIdentidad, null);

            guardando = true;
            guardadoSoloElMensaje = soloElMensaje;
            await unitOfWork.SaveChangesAsync(cancellationToken);
            return (Paso.Guardado, destino.Conversacion.Id);
        }

        async Task<(Paso Paso, Guid? Donde)> DarPasoBloqueandoAsync(int intento, CancellationToken cancellationToken)
        {
            (Paso Paso, Guid? Donde) dado = default;
            await transaccion.EjecutarAsync(async ct =>
            {
                dado = await DarPasoAsync(intento, bloqueando: true, ct);
                // Sin nada guardado se deshace: no hay nada que confirmar y el bloqueo se suelta.
                return dado.Paso == Paso.Guardado ? Result.Exito() : Result.Fallo(Error.Crear("RegistroEnvioAceptado.SinGuardar", "El intento no guardó nada."));
            }, cancellationToken);
            return dado;
        }

        // Los intentos van seguidos: ante un corte, la espera la ponen los reintentos de la base, dentro del tope.
        for (var intento = 1; intento <= MaximoIntentos + 2 && !reloj.IsCancellationRequested; intento++)
        {
            // Basta con que choque el último de los que comparan: los anteriores pueden haber fallado por otra causa. Si lo que
            // falló en el anterior fue seguir el vínculo, el que queda es el que bloquea sin seguirlo.
            if (intento > MaximoIntentos)
            {
                if (_falloAlSeguirElVinculo)
                    intento = MaximoIntentos + 2;
                else if (intento > MaximoIntentos + 1 || fallo is not DbUpdateConcurrencyException)
                    break;
            }

            guardando = false;
            try
            {
                var (paso, donde) = intento > MaximoIntentos
                    ? await DarPasoBloqueandoAsync(intento, reloj.Token)
                    : await DarPasoAsync(intento, bloqueando: false, reloj.Token);
                if (paso == Paso.OtraIdentidad)
                    return (IdentidadCambiada(envio, conversacionFija ?? conversacionId), null);

                if (paso == Paso.SinDestino)
                {
                    // Repetir no lo cambia. La conversación de la que salió ha dejado de verse desde este Tenant, así que tampoco
                    // se ve desde aquí si el mensaje llegó a guardarse; un hilo en el que no se debe escribir sí se ve.
                    guardadoIncierto |= conversacionFija is not null;
                    (conversacionId, esNueva) = (conversacionFija, false);
                    break;
                }

                // También si ya constaba: la base repite el intento cuando se pierde la confirmación de la vez anterior.
                return await ConstaEnAsync(donde!.Value, guardadoSoloElMensaje, reloj.Token);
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
        using var plazo = new CancellationTokenSource(TopeDelFinal);
        var (seSabe, dondeQuedo) = await ComprobarAlTerminarAsync(ElMensaje, envio, plazo.Token);
        if (dondeQuedo is { } quedo)
            return await ConstaEnAsync(quedo, guardadoSoloElMensaje, plazo.Token);

        logger.LogError(
            "El mensaje se envió por {Canal} pero no se pudo registrar localmente en la conversación {ConversacionId}. Requiere reconciliación manual. {Diagnostico}",
            envio.Proveedor, conversacionFija ?? conversacionId, fallo is null ? null : DiagnosticoExcepcion.Describir(fallo));
        // Sin que conste, un hilo buscado no se devuelve: ningún fallo dice si siguió siendo de quien envía.
        return (seSabe && !guardadoIncierto ? ResultadoRegistro.NoConsta : ResultadoRegistro.Incierto, conversacionFija);
    }

    /// <summary>
    /// ¿Sigue el circuito con la identidad que autorizó el envío y en el mismo Tenant propietario? Compara quién es, por qué vía
    /// accede y en qué Tenant escribiría ahora: la identidad sola no lo dice. No compara el Encargo de administración: es el
    /// techo del rol, se resuelve de nuevo durante el Command y no cambia de quién es la escritura.
    /// </summary>
    public async Task<bool> SigueLaIdentidadAsync(EnvioAceptado envio)
    {
        var actual = await actorAuditoria.ObtenerAsync();
        return tenantActual.TenantId == envio.TenantPropietarioId
            && (actual with { EncargoAdministracionId = null }) == (envio.AutorizadoPor with { EncargoAdministracionId = null });
    }

    /// <summary>Con el mensaje ya guardado, no poder comprobarlo se trata como que cambió: no se escribe nada más.</summary>
    private async Task<bool> SeConfirmaLaIdentidadAsync(EnvioAceptado envio)
    {
        try
        {
            return await SigueLaIdentidadAsync(envio);
        }
#pragma warning disable CA1031 // El mensaje ya consta: que falle una comprobación no puede hacer que se registre otra vez.
        catch (Exception)
#pragma warning restore CA1031
        {
            return false;
        }
    }

    private ResultadoRegistro IdentidadCambiada(EnvioAceptado envio, Guid? conversacionId)
    {
        Soltar();
        logger.LogError(
            "El mensaje se envió por {Canal} pero no se pudo confirmar su registro en la conversación {ConversacionId}: el circuito ya no tiene la identidad que autorizó el envío. Requiere reconciliación manual.",
            envio.Proveedor, conversacionId);
        return ResultadoRegistro.Incierto;
    }

    /// <summary>
    /// El mensaje ya consta, así que nada de aquí lanza ni cambia el resultado: se registraría otra vez. Con otra identidad no
    /// se lee ni se escribe más.
    ///
    /// <para>
    /// Vincular la conversación a otra mueve los mensajes que hubiera, y un intento posterior escribe ya en la de destino. Cuando
    /// no se pudo determinar cuál es, o ha cambiado de titular, el mensaje se queda donde casi nadie lo verá: de eso avisa la traza.
    /// </para>
    /// </summary>
    /// <param name="conversacionId">En la que está el mensaje, que puede no ser de la que salió.</param>
    /// <param name="soloElMensaje">Se guardó sin la fila de la conversación.</param>
    private async Task<ResultadoRegistro> ConstaAsync(
        Func<IQueryable<Mensaje>> elMensaje, EnvioAceptado envio, Guid conversacionId, bool soloElMensaje, CancellationToken cancellationToken)
    {
        if (!await SeConfirmaLaIdentidadAsync(envio))
        {
            Soltar();
            logger.LogError(
                "El mensaje enviado por {Canal} consta en la conversación {ConversacionId}, pero no se pudo confirmar que el circuito conservara mientras se guardaba la identidad que autorizó el envío: revisa a quién lo atribuye la auditoría y la fecha del último mensaje. Requiere reconciliación manual.",
                envio.Proveedor, conversacionId);
            return ResultadoRegistro.Consta;
        }

        if (soloElMensaje)
            await AdelantarFechaAsync(envio, conversacionId);

        try
        {
            if (await repositorio.ObtenerAnclaGuardadaAsync(conversacionId, cancellationToken) is { Absorbida: true }
                && await elMensaje().AnyAsync(m => m.ConversacionId == conversacionId, cancellationToken))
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

    /// <summary>
    /// La bandeja filtra y ordena por la fecha del último mensaje, que el intento sin la fila de la conversación no guardó.
    /// Con su propio plazo: ese intento es el último y puede haber agotado el del registro.
    /// </summary>
    private async Task AdelantarFechaAsync(EnvioAceptado envio, Guid conversacionId)
    {
        // La conversación cargada deja de ser la guardada: que lo siguiente que haga el circuito la vuelva a leer.
        Soltar();
        try
        {
            using var plazo = new CancellationTokenSource(TopeDelFinal);
            await repositorio.AdelantarFechaUltimoMensajeAsync(conversacionId, envio.AceptadoEnUtc, plazo.Token);
            logger.LogWarning(
                "El mensaje enviado por {Canal} consta en la conversación {ConversacionId}, pero otros cambios seguidos en ella solo dejaron guardar el mensaje: comprueba si su destinatario quedó identificado.",
                envio.Proveedor, conversacionId);
        }
#pragma warning disable CA1031 // El mensaje ya consta: que falle su fecha no puede hacer que se registre otra vez.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            logger.LogError(
                "El mensaje enviado por {Canal} consta en la conversación {ConversacionId}, pero no se pudo actualizar la fecha de su último mensaje. Requiere reconciliación manual. {Diagnostico}",
                envio.Proveedor, conversacionId, DiagnosticoExcepcion.Describir(ex));
        }
    }

    /// <summary>La conversación en la que está guardado el mensaje, o null si no lo está.</summary>
    private static Task<Guid?> DondeConstaAsync(Func<IQueryable<Mensaje>> elMensaje, CancellationToken cancellationToken) =>
        elMensaje().Select(m => (Guid?)m.ConversacionId).FirstOrDefaultAsync(cancellationToken);

    /// <summary>Sin <c>SeSabe</c>, no se pudo comprobar.</summary>
    private async Task<(bool SeSabe, Guid? Donde)> ComprobarAlTerminarAsync(
        Func<IQueryable<Mensaje>> elMensaje, EnvioAceptado envio, CancellationToken cancellationToken)
    {
        try
        {
            return await SigueLaIdentidadAsync(envio) ? (true, await DondeConstaAsync(elMensaje, cancellationToken)) : (false, null);
        }
#pragma warning disable CA1031 // El mensaje ya salió: ningún fallo de su registro puede llegar a quien lo envió.
        catch (Exception)
#pragma warning restore CA1031
        {
            return (false, null);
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

    private void Soltar() => _ = descarteCambios.DescartarTrasEnviar(logger);
}
