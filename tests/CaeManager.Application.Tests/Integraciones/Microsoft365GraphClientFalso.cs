using CaeManager.Application.Integraciones;
using CaeManager.Domain.Common;

namespace CaeManager.Application.Tests.Integraciones;

/// <summary>Fake en memoria — nunca llama a red real (ver Project-Hydra-Negocio/tecnico/CODING_STANDARDS.md).</summary>
public class Microsoft365GraphClientFalso : IMicrosoft365GraphClient
{
    public bool FallaRefresco { get; set; }
    public bool FallaEnvio { get; set; }
    public bool Incierto { get; set; }
    public DateTime EntregaNuevoUtc { get; private set; }

    /// <summary>Llamadas a cualquiera de los dos envíos: la cuenta que prueba que algo salió, o que no.</summary>
    public int VecesEnviado { get; private set; }

    public bool FallaCreacionSuscripcion { get; set; }
    public string AccessTokenDevuelto { get; set; } = "access-token-falso";
    public string RefreshTokenDevuelto { get; set; } = "refresh-token-falso";
    public DateTime AccessTokenExpiraUtcDevuelto { get; set; } = DateTime.UtcNow.AddHours(1);
    public string? UltimoMensajeExternoIdRespondido { get; private set; }
    public MensajeEnviadoGraphDto MensajeEnviadoADevolver { get; set; } = new("msg-ext-falso-123", "hilo-ext-falso-456");
    public MensajeGraphDto? MensajeADevolver { get; set; }

    /// <summary>Para una notificación con varios mensajes; el que no está aquí cae en <see cref="MensajeADevolver"/>.</summary>
    public Dictionary<string, MensajeGraphDto> MensajesPorId { get; } = [];

    public string? UltimoCuerpoRespondido { get; private set; }
    public IReadOnlyList<string?> MensajeIdsADevolver { get; set; } = [];
    public string? ClientStateADevolver { get; set; }
    public string? SubscriptionIdADevolver { get; set; }
    public IReadOnlyList<CarpetaGraphDto> CarpetasADevolver { get; set; } = [];
    public IReadOnlyList<MensajeResumenGraphDto> MensajesADevolver { get; set; } = [];
    public byte[] ContenidoAdjuntoADevolver { get; set; } = [];

    public string ConstruirUrlAutorizacion(string redirectUri, string state) => $"https://login.microsoftonline.com/common/authorize?state={state}";

    public Task<Result<TokensGraphDto>> IntercambiarCodigoPorTokensAsync(string code, string redirectUri, CancellationToken cancellationToken) =>
        Task.FromResult(Result.Exito(new TokensGraphDto(AccessTokenDevuelto, RefreshTokenDevuelto, AccessTokenExpiraUtcDevuelto, DirectorioDevuelto)));

    /// <summary>El claim «tid» del token que devuelve el canje; null, un token sin directorio legible.</summary>
    public string? DirectorioDevuelto { get; set; } = "11111111-2222-3333-4444-555555555555";

    public int VecesRefrescado { get; private set; }

    /// <summary>La cancelación que recibió cada canje de token (refresco o token de aplicación), en orden.</summary>
    public List<CancellationToken> CancelacionesDeToken { get; } = [];

    public Task<Result<TokensGraphDto>> RefrescarTokensAsync(string refreshToken, CancellationToken cancellationToken)
    {
        VecesRefrescado++;
        CancelacionesDeToken.Add(cancellationToken);
        return Task.FromResult(FallaRefresco
            ? Result.Fallo<TokensGraphDto>(Error.Crear("Integraciones.Microsoft365.ErrorAutenticacion", "fallo simulado"))
            : Result.Exito(new TokensGraphDto(AccessTokenDevuelto, RefreshTokenDevuelto, AccessTokenExpiraUtcDevuelto)));
    }

    public List<string> DirectoriosConTokenDeAplicacion { get; } = [];

    public Task<Result<TokenAplicacionGraphDto>> ObtenerTokenAplicacionAsync(string directorioId, CancellationToken cancellationToken)
    {
        DirectoriosConTokenDeAplicacion.Add(directorioId);
        CancelacionesDeToken.Add(cancellationToken);
        AlObtenerTokenAplicacion?.Invoke();
        if (ErrorTokenAplicacion is { } error)
            return Task.FromResult(Result.Fallo<TokenAplicacionGraphDto>(error));
        return Task.FromResult(FallaTokenAplicacion
            ? Result.Fallo<TokenAplicacionGraphDto>(Error.Crear("Integraciones.Microsoft365.PermisoSinAcotar", "fallo simulado"))
            : Result.Exito(new TokenAplicacionGraphDto("token-aplicacion-falso", DateTime.UtcNow.AddHours(1))));
    }

    /// <summary>Se invoca al pedir el token de aplicación, antes de responder: simula lo que pasa mientras se pide.</summary>
    public Action? AlObtenerTokenAplicacion { get; set; }

    /// <summary>El directorio no da token de aplicación (sin consentimiento o con permiso de correo sin acotar).</summary>
    public bool FallaTokenAplicacion { get; set; }

    /// <summary>Error concreto que devuelve la petición del token de aplicación; null, ninguno.</summary>
    public Error? ErrorTokenAplicacion { get; set; }

    /// <summary>Dirección del buzón propio que devuelve <c>/me</c>.</summary>
    public string BuzonEmailPropio { get; set; } = "buzon@cliente-falso.test";

    /// <summary>Error que devuelve la lectura del perfil (<c>/me</c>); null, éxito.</summary>
    public Error? ErrorBuzonEmail { get; set; }

    public Task<Result<string>> ObtenerBuzonEmailAsync(string accessToken, CancellationToken cancellationToken) =>
        Task.FromResult(ErrorBuzonEmail is { } error ? Result.Fallo<string>(error) : Result.Exito(BuzonEmailPropio));

    /// <summary>Cada buzón sobre el que se pidió algo a Graph, en orden: prueba que una conexión compartida no cae en /me.</summary>
    public List<BuzonGraph> BuzonesUsados { get; } = [];

    public int VecesSuscrito { get; private set; }

    /// <summary>
    /// Identidad de cada buzón por su dirección en minúsculas; sin entrada, la propia dirección. Dos alias del
    /// mismo buzón se simulan dándoles la misma identidad.
    /// </summary>
    public Dictionary<string, string> IdentidadesPorDireccion { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Identidad del buzón propio (<c>/me</c>), que no tiene dirección en la ruta.</summary>
    public string IdentidadBuzonPropio { get; set; } = "inbox-propio";

    /// <summary>Error que devuelve la sonda de identidad; null, éxito.</summary>
    public Error? ErrorIdentidadBuzon { get; set; }

    /// <summary>Direcciones de compartido cuya sonda de identidad lanza una excepción en vez de devolver un resultado.</summary>
    public HashSet<string> DireccionesQueLanzanEnIdentidad { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Tokens con los que se pidió la identidad, en orden: prueba que la sonda del compartido usa el de aplicación.</summary>
    public List<string> TokensDeIdentidad { get; } = [];

    /// <summary>Se ejecuta durante la lectura de la identidad: simula lo que pasa mientras dura la llamada a Graph.</summary>
    public Action? AlLeerIdentidad { get; set; }

    public Task<Result<string>> ObtenerIdentidadBuzonAsync(string accessToken, BuzonGraph buzon, CancellationToken cancellationToken)
    {
        AlLeerIdentidad?.Invoke();
        BuzonesUsados.Add(buzon);
        TokensDeIdentidad.Add(accessToken);
        if (buzon.EsCompartido && DireccionesQueLanzanEnIdentidad.Contains(buzon.Direccion))
            throw new InvalidOperationException("fallo inesperado simulado");
        if (ErrorIdentidadBuzon is { } error)
            return Task.FromResult(Result.Fallo<string>(error));

        var identidad = !buzon.EsCompartido
            ? IdentidadBuzonPropio
            : IdentidadesPorDireccion.GetValueOrDefault(buzon.Direccion) ?? $"inbox-{buzon.Direccion.ToLowerInvariant()}";
        return Task.FromResult(Result.Exito(identidad));
    }

    /// <summary>Direcciones en las que el mensaje de origen pide la respuesta (Reply-To).</summary>
    public IReadOnlyList<string> ResponderADelOrigen { get; set; } = [];

    /// <summary>Quién escribió el mensaje de origen según Graph; null, la dirección a la que se responda.</summary>
    public string? RemitenteDelOrigen { get; set; }

    /// <summary>A quién salió la última respuesta.</summary>
    public string? UltimoDestinoRespondido { get; private set; }

    /// <summary>Id inmutable que devuelve una respuesta con marca (la de /reply no devuelve ninguno, como el cliente real).</summary>
    public const string IdRespuestaConMarca = "respuesta-marcada-123";

    /// <summary>
    /// Como el cliente real: la respuesta evalúa la puerta del llamador antes de enviar y, si no la pasa, no sale
    /// ni cuenta como enviada.
    /// </summary>
    public async Task<Result<string?>> EnviarRespuestaAsync(
        string accessToken, BuzonGraph buzon, string mensajeExternoIdOrigen, DestinoRespuesta destino, string cuerpoHtml,
        IReadOnlyList<AdjuntoParaEnviarDto>? adjuntos, CancellationToken cancellationToken, bool contenidoIaRevisada = false,
        Func<CancellationToken, Task<bool>>? puertaAntesDeEnviar = null)
    {
        BuzonesUsados.Add(buzon);
        UltimosAdjuntos = adjuntos;
        // Lo que hace el cliente real con el Reply-To del mensaje: la decisión es la misma función.
        if (new DireccionesDeRespuesta(RemitenteDelOrigen ?? destino.Direccion, ResponderADelOrigen).Comprobar(destino) is { } rechazo)
            return Result.Fallo<string?>(rechazo);
        if (puertaAntesDeEnviar is not null && !await puertaAntesDeEnviar(cancellationToken))
            return Result.Fallo<string?>(ErroresBuzonSinVerificar.Crear());

        VecesEnviado++;
        UltimoDestinoRespondido = destino.Direccion;
        UltimoMensajeExternoIdRespondido = mensajeExternoIdOrigen;
        UltimoCuerpoRespondido = cuerpoHtml;
        UltimaMarcaIaRevisada = contenidoIaRevisada;
        return FallaEnvio
            ? Result.Fallo<string?>(Error.Crear("Integraciones.Microsoft365.ErrorEnvio", "fallo simulado"))
            : Result.Exito<string?>(contenidoIaRevisada ? IdRespuestaConMarca : null);
    }

    /// <summary>
    /// Como el cliente real: crea el borrador, evalúa la puerta del llamador y solo si la pasa lo envía. Un borrador
    /// que no pasa la puerta no cuenta como enviado y queda en <see cref="BorradoresNoEnviados"/>.
    /// </summary>
    public async Task<Result<MensajeEnviadoGraphDto>> EnviarNuevoMensajeAsync(
        string accessToken, BuzonGraph buzon, IReadOnlyList<string> destinatarios, string asunto, string cuerpoHtml,
        IReadOnlyList<AdjuntoParaEnviarDto>? adjuntos, Func<CancellationToken, Task<bool>> puertaAntesDeEnviar,
        CancellationToken cancellationToken, IReadOnlyList<string>? copia = null, bool contenidoIaRevisada = false)
    {
        BuzonesUsados.Add(buzon);
        BorradoresCreados++;
        UltimosAdjuntos = adjuntos;
        UltimaMarcaIaRevisada = contenidoIaRevisada;
        if (!await puertaAntesDeEnviar(cancellationToken))
        {
            BorradoresNoEnviados++;
            return Result.Fallo<MensajeEnviadoGraphDto>(ErroresBuzonSinVerificar.Crear());
        }

        VecesEnviado++;
        UltimaCopia = copia;
        EntregaNuevoUtc = DateTime.UtcNow;
        if (Incierto)
            return Result.Fallo<MensajeEnviadoGraphDto>(EnvioIncierto.Correo);
        return FallaEnvio
            ? Result.Fallo<MensajeEnviadoGraphDto>(Error.Crear("Integraciones.Microsoft365.ErrorEnvio", "fallo simulado"))
            : Result.Exito(MensajeEnviadoADevolver);
    }

    /// <summary>Los adjuntos con los que se llamó por última vez a cualquiera de los dos envíos.</summary>
    public IReadOnlyList<AdjuntoParaEnviarDto>? UltimosAdjuntos { get; private set; }

    /// <summary>Si la última llamada a un envío pidió la cabecera de contenido de IA revisado (issue #2007); null sin envío.</summary>
    public bool? UltimaMarcaIaRevisada { get; private set; }

    /// <summary>Las direcciones en copia con las que se llamó por última vez a <see cref="EnviarNuevoMensajeAsync"/>.</summary>
    public IReadOnlyList<string>? UltimaCopia { get; private set; }

    /// <summary>Borradores de mensaje nuevo creados, se enviaran o no.</summary>
    public int BorradoresCreados { get; private set; }

    /// <summary>Borradores creados que no se enviaron porque la puerta del llamador dijo que no.</summary>
    public int BorradoresNoEnviados { get; private set; }

    public Task<Result<MensajeGraphDto>> ObtenerMensajeAsync(
        string accessToken, BuzonGraph buzon, string mensajeId, CancellationToken cancellationToken) =>
        Registrar(buzon, (ErroresLecturaPorId.GetValueOrDefault(mensajeId) ?? ErrorLecturaMensaje) is { } error
            ? Result.Fallo<MensajeGraphDto>(error)
            : (MensajesPorId.GetValueOrDefault(mensajeId) ?? MensajeADevolver) is not { } mensaje
                // Sin mensaje configurado: el 404 de Graph, un mensaje borrado entre la notificación y la lectura.
                ? Result.Fallo<MensajeGraphDto>(Error.Crear(CodigosErrorMicrosoft365.MensajeNoEncontrado, "sin mensaje configurado"))
                : Result.Exito(mensaje));

    /// <summary>Fallo de lectura que no es un 404 (403, 429, 5xx, timeout); null, el comportamiento normal.</summary>
    public Error? ErrorLecturaMensaje { get; set; }

    /// <summary>Fallo de lectura que no es un 404, solo para el mensaje con ese Id.</summary>
    public Dictionary<string, Error> ErroresLecturaPorId { get; } = [];

    public Task<Result<byte[]>> ObtenerContenidoAdjuntoAsync(
        string accessToken, BuzonGraph buzon, string mensajeId, string adjuntoExternoId, CancellationToken cancellationToken) =>
        Registrar(buzon, Result.Exito(ContenidoAdjuntoADevolver));

    /// <summary>Como el cliente real: la puerta se evalúa una vez por carpeta, antes de pedir sus hijas.</summary>
    public async Task<Result<IReadOnlyList<CarpetaGraphDto>>> ListarCarpetasAsync(
        string accessToken, BuzonGraph buzon, Func<CancellationToken, Task<bool>> puertaEntrePeticiones, CancellationToken cancellationToken)
    {
        foreach (var _ in CarpetasADevolver)
        {
            if (!await puertaEntrePeticiones(cancellationToken))
                return await Registrar(buzon, Result.Fallo<IReadOnlyList<CarpetaGraphDto>>(ErroresBuzonSinVerificar.Crear()));
        }

        return await Registrar(buzon, Result.Exito(CarpetasADevolver));
    }

    public Task<Result<IReadOnlyList<MensajeResumenGraphDto>>> ListarMensajesAsync(
        string accessToken, BuzonGraph buzon, string carpetaExternoId, int top, int skip, CancellationToken cancellationToken)
    {
        ListadosPedidos.Add((carpetaExternoId, top, skip));
        return Registrar(buzon, ErrorListado is { } error
            ? Result.Fallo<IReadOnlyList<MensajeResumenGraphDto>>(error)
            : Result.Exito<IReadOnlyList<MensajeResumenGraphDto>>(MensajesADevolver.Skip(skip).Take(top).ToList()));
    }

    /// <summary>Cada página pedida a <see cref="ListarMensajesAsync"/>: carpeta, tamaño y desplazamiento.</summary>
    public List<(string Carpeta, int Top, int Skip)> ListadosPedidos { get; } = [];

    /// <summary>Fallo del listado de una carpeta; null, éxito.</summary>
    public Error? ErrorListado { get; set; }

    public Task<Result<SuscripcionGraphDto>> CrearSuscripcionAsync(
        string accessToken, BuzonGraph buzon, string notificationUrl, string clientState, CancellationToken cancellationToken)
    {
        VecesSuscrito++;
        ClientStatesSuscritos.Add(clientState);
        AlCrearSuscripcion?.Invoke();
        if (ExcepcionCreacionSuscripcion is { } excepcion)
            throw excepcion;

        return Registrar(buzon, ErrorCreacionSuscripcion is { } errorCreacion
            ? Result.Fallo<SuscripcionGraphDto>(errorCreacion)
            : FallaCreacionSuscripcion
            ? Result.Fallo<SuscripcionGraphDto>(Error.Crear("Integraciones.Microsoft365.ErrorApi", "fallo simulado"))
            : Result.Exito(new SuscripcionGraphDto("suscripcion-falsa", DateTime.UtcNow.AddDays(3))));
    }

    /// <summary>Se invoca al pedir la creación de una suscripción, antes de responder (p. ej. para ver qué estaba guardado ya).</summary>
    public Action? AlCrearSuscripcion { get; set; }

    /// <summary>Excepción que lanza la creación de suscripción (p. ej. una cancelación del POST); null, no lanza.</summary>
    public Exception? ExcepcionCreacionSuscripcion { get; set; }

    /// <summary>Fallo concreto de la creación de suscripción (p. ej. transitorio); null, el de <see cref="FallaCreacionSuscripcion"/>.</summary>
    public Error? ErrorCreacionSuscripcion { get; set; }

    /// <summary>El clientState de cada suscripción creada.</summary>
    public List<string> ClientStatesSuscritos { get; } = [];

    /// <summary>Base de la URL del webhook; null simula la falta de URL pública.</summary>
    public string? UrlPublicaBase { get; set; } = "https://app.operador.test";

    public string? UrlNotificacion(Guid conexionId) =>
        UrlPublicaBase is null ? null : $"{UrlPublicaBase}/api/integraciones/webhooks/microsoft365/{conexionId}";

    private Task<T> Registrar<T>(BuzonGraph buzon, T resultado)
    {
        BuzonesUsados.Add(buzon);
        return Task.FromResult(resultado);
    }

    public Task<Result<SuscripcionGraphDto>> RenovarSuscripcionAsync(string accessToken, string graphSubscriptionId, CancellationToken cancellationToken)
    {
        SuscripcionesRenovadas.Add(graphSubscriptionId);
        AlRenovarSuscripcion?.Invoke(graphSubscriptionId);
        return Task.FromResult(ErroresRenovacion.TryGetValue(graphSubscriptionId, out var error)
            ? Result.Fallo<SuscripcionGraphDto>(error)
            : Result.Exito(new SuscripcionGraphDto(graphSubscriptionId, DateTime.UtcNow.AddDays(3))));
    }

    /// <summary>
    /// Se invoca durante la renovación, antes de responder: simula lo que pasa mientras dura la petición (que la
    /// suscripción expire) o fotografía qué estaba guardado ya cuando salió la llamada.
    /// </summary>
    public Action<string>? AlRenovarSuscripcion { get; set; }

    /// <summary>Cada renovación pedida a Graph, por id de suscripción.</summary>
    public List<string> SuscripcionesRenovadas { get; } = [];

    /// <summary>Renovaciones que fallan, por id de suscripción; las demás renuevan tres días.</summary>
    public Dictionary<string, Error> ErroresRenovacion { get; } = [];

    public List<string> SuscripcionesEliminadas { get; } = [];

    public Task<Result> EliminarSuscripcionAsync(string accessToken, string graphSubscriptionId, CancellationToken cancellationToken)
    {
        SuscripcionesEliminadas.Add(graphSubscriptionId);
        AlEliminarSuscripcion?.Invoke();
        if (ExcepcionEliminacion is { } excepcion)
            throw excepcion;

        return Task.FromResult(ErrorEliminacion is { } error ? Result.Fallo(error) : Result.Exito());
    }

    /// <summary>Excepción que lanza el borrado de suscripción (resultado incierto); null, no lanza.</summary>
    public Exception? ExcepcionEliminacion { get; set; }

    /// <summary>Se invoca al pedir el borrado de una suscripción (p. ej. para ver qué estaba guardado ya).</summary>
    public Action? AlEliminarSuscripcion { get; set; }

    /// <summary>Fallo del borrado de suscripción; null, éxito.</summary>
    public Error? ErrorEliminacion { get; set; }

    /// <summary>
    /// Respuestas del listado de la recuperación del hueco, en el orden en que se piden: la n-ésima petición recibe la
    /// n-ésima página, sea cual sea su fecha. Pasadas las de la lista, una página vacía sin más detrás.
    /// </summary>
    public List<Result<PaginaMensajesRecibidosGraphDto>> PaginasRecibidos { get; } = [];

    /// <summary>Cada petición del listado de la recuperación: buzón y fecha desde la que lista.</summary>
    public List<(BuzonGraph Buzon, DateTime DesdeUtc)> ListadosRecibidosPedidos { get; } = [];

    /// <summary>Se ejecuta en cada petición del listado de la recuperación, antes de responder (para simular carreras).</summary>
    public Action<int>? AlListarRecibidos { get; set; }

    public Task<Result<PaginaMensajesRecibidosGraphDto>> ListarRecibidosDesdeAsync(
        string accessToken, BuzonGraph buzon, DateTime desdeUtc, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var indice = ListadosRecibidosPedidos.Count;
        ListadosRecibidosPedidos.Add((buzon, desdeUtc));
        AlListarRecibidos?.Invoke(indice);
        if (BuzonSimulado is { } simulado)
        {
            // ge redondeado hacia abajo al segundo, en orden de recepción; dentro del segundo, al revés del Id, para que
            // nada dependa por casualidad de que el listado por fecha ya venga en orden de Id.
            var desde = new DateTime(desdeUtc.Ticks - desdeUtc.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
            return Task.FromResult(PaginaSimulada(simulado
                .Where(m => m.RecibidoUtc >= desde)
                .OrderBy(m => m.RecibidoUtc)
                .ThenByDescending(m => m.MensajeExternoId, StringComparer.Ordinal)));
        }

        return Task.FromResult(indice < PaginasRecibidos.Count
            ? PaginasRecibidos[indice]
            : Result.Exito(new PaginaMensajesRecibidosGraphDto([], false)));
    }

    /// <summary>
    /// Buzón simulado (issue #2263): si no es null, los dos listados de la recuperación se calculan sobre él con la
    /// semántica que se pide a Graph (ge el segundo; eq el segundo y id gt, en orden ordinal de Id), en páginas de
    /// <see cref="TamanoPaginaSimulada"/>, en vez de servir <see cref="PaginasRecibidos"/> y <see cref="PaginasEnSegundo"/>.
    /// </summary>
    public List<MensajeRecibidoGraphDto>? BuzonSimulado { get; set; }

    /// <summary>Tamaño de página del buzón simulado: el $top del adaptador, a escala.</summary>
    public int TamanoPaginaSimulada { get; set; } = 3;

    /// <summary>Respuestas del recorrido por Id de un segundo, en el orden en que se piden (sin buzón simulado).</summary>
    public List<Result<PaginaMensajesRecibidosGraphDto>> PaginasEnSegundo { get; } = [];

    /// <summary>Cada petición del recorrido por Id de un segundo: buzón, segundo y desempate.</summary>
    public List<(BuzonGraph Buzon, DateTime SegundoUtc, string? DespuesDeId)> ListadosEnSegundoPedidos { get; } = [];

    public Task<Result<PaginaMensajesRecibidosGraphDto>> ListarRecibidosEnSegundoAsync(
        string accessToken, BuzonGraph buzon, DateTime segundoUtc, string? despuesDeId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var indice = ListadosEnSegundoPedidos.Count;
        ListadosEnSegundoPedidos.Add((buzon, segundoUtc, despuesDeId));
        if (BuzonSimulado is { } simulado)
            return Task.FromResult(PaginaSimulada(simulado
                .Where(m => m.RecibidoUtc == segundoUtc
                    && (despuesDeId is null || string.CompareOrdinal(m.MensajeExternoId, despuesDeId) > 0))
                .OrderBy(m => m.MensajeExternoId, StringComparer.Ordinal)));

        return Task.FromResult(indice < PaginasEnSegundo.Count
            ? PaginasEnSegundo[indice]
            : Result.Exito(new PaginaMensajesRecibidosGraphDto([], false)));
    }

    private Result<PaginaMensajesRecibidosGraphDto> PaginaSimulada(IEnumerable<MensajeRecibidoGraphDto> ordenados)
    {
        var lista = ordenados.ToList();
        return Result.Exito(new PaginaMensajesRecibidosGraphDto([.. lista.Take(TamanoPaginaSimulada)], lista.Count > TamanoPaginaSimulada));
    }

    public string ConstruirPayloadRecuperacion(IReadOnlyList<string> mensajeIds) => "recuperacion:" + string.Join(",", mensajeIds);

    public IReadOnlyList<string?> ExtraerMensajeIdsDeNotificacion(string payloadJson) =>
        payloadJson.StartsWith("recuperacion:", StringComparison.Ordinal)
            ? payloadJson["recuperacion:".Length..].Split(',')
            : MensajeIdsADevolver;

    public string? ExtraerClientStateDeNotificacion(string payloadJson) => ClientStateADevolver;

    public string? ExtraerSubscriptionIdDeNotificacion(string payloadJson) => SubscriptionIdADevolver;
}
