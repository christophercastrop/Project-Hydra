using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Integraciones;

namespace CaeManager.Application.Tests.Comunicaciones;

/// <summary>Fake en memoria — los handlers de Application se prueban sin base de datos (ver Project-Hydra-Negocio/tecnico/CODING_STANDARDS.md).</summary>
public class ConversacionRepositorioFalso : IConversacionRepository, IMensajesExternosIngeridos
{
    public Task<Conversacion?> ObtenerUltimaCerradaPorHiloExternoAsync(
        Guid conexionIntegracionId, string hiloExternoId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Conversaciones
            .Where(c => c.ConexionIntegracionId == conexionIntegracionId && c.HiloExternoId == hiloExternoId
                        && c.Estado == EstadoConversacion.Cerrada)
            .OrderByDescending(c => c.EstadoDesdeUtc).ThenByDescending(c => c.Id).FirstOrDefault());

    public List<Conversacion> Conversaciones { get; } = [];

    /// <summary>
    /// Lo que el circuito ya tenía rastreado cuando otra persona guardó cambios: como EF, <see cref="ObtenerPorIdAsync"/>
    /// devuelve esta instancia aunque la «base» (<see cref="Conversaciones"/>) tenga otra con el mismo Id.
    /// </summary>
    private readonly Dictionary<Guid, Conversacion> _rastreadas = [];

    /// <summary>
    /// Deja <paramref name="rastreada"/> como la instancia desfasada del circuito y <paramref name="guardada"/> como lo que
    /// hay en la base, con el mismo Id. Sin llamarlo, lo rastreado y lo guardado son la misma instancia.
    /// </summary>
    public void DejarDesfasada(Conversacion rastreada, Conversacion guardada)
    {
        typeof(CaeManager.Domain.Common.Entity).GetProperty(nameof(CaeManager.Domain.Common.Entity.Id))!.SetValue(guardada, rastreada.Id);
        Conversaciones.RemoveAll(c => c.Id == rastreada.Id);
        Conversaciones.Add(guardada);
        _rastreadas[rastreada.Id] = rastreada;
    }

    public Task<Conversacion?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(_rastreadas.TryGetValue(id, out var rastreada)
            ? rastreada
            : Conversaciones.FirstOrDefault(c => c.Id == id));

    /// <summary>
    /// Conversaciones con cambios del circuito sin guardar: como el repositorio real, <see cref="ObtenerActualPorIdAsync"/>
    /// no las relee y devuelve la instancia rastreada.
    /// </summary>
    public HashSet<Guid> ConCambiosPendientes { get; } = [];

    /// <summary>Se invoca antes de cada relectura por Id: permite que otra persona cambie la «base» entre buscar el hilo y releerlo.</summary>
    public Action<Guid>? AlReleer { get; set; }

    public Task<Conversacion?> ObtenerActualPorIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        AlReleer?.Invoke(id);
        if (!ConCambiosPendientes.Contains(id))
            _rastreadas.Remove(id);
        if (Conversaciones.FirstOrDefault(c => c.Id == id) is { } guardada)
            _mensajesGuardados[id] = [.. guardada.Mensajes.Select(m => m.Id)];
        return ObtenerPorIdAsync(id, cancellationToken);
    }

    private readonly Dictionary<Guid, HashSet<Guid>> _mensajesGuardados = [];

    /// <summary>
    /// Quita los mensajes añadidos desde la última lectura de lo guardado. La «base» y el circuito comparten aquí la instancia,
    /// así que sin esto una relectura encontraría en ella el mensaje cuyo guardado falló.
    /// </summary>
    public void SoltarMensajesSinGuardar()
    {
        var campo = typeof(Conversacion).GetField("_mensajes", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        foreach (var conversacion in Conversaciones)
            if (_mensajesGuardados.TryGetValue(conversacion.Id, out var guardados))
                ((List<Mensaje>)campo.GetValue(conversacion)!).RemoveAll(m => !guardados.Contains(m.Id));
    }

    /// <summary>Se invoca en cada lectura del ancla guardada, con su número (1 = al abrir la puerta): permite cambiar la «base» entre medias.</summary>
    public Action<int>? AlLeerAncla { get; set; }

    public int VecesLeidaAncla { get; private set; }

    public Task<AnclaGuardadaConversacion?> ObtenerAnclaGuardadaAsync(Guid id, CancellationToken cancellationToken = default)
    {
        VecesLeidaAncla++;
        AlLeerAncla?.Invoke(VecesLeidaAncla);
        return Task.FromResult(Conversaciones.Where(c => c.Id == id)
            .Select(c => new AnclaGuardadaConversacion(
                c.ClienteId, c.EmpresaId, c.ConexionIntegracionId, c.Version, c.Estado, c.EstadoDesdeUtc, Absorbidas.Contains(c.Id)))
            .FirstOrDefault());
    }

    /// <summary>Conversaciones que en la «base» ya se vincularon a otra.</summary>
    public HashSet<Guid> Absorbidas { get; } = [];

    public bool HayCambiosPendientes() => ConCambiosPendientes.Count > 0;

    public bool TieneCambiosPendientes(Guid id) => ConCambiosPendientes.Contains(id);

    /// <summary>Conversaciones cuya versión se pidió comparar al guardar.</summary>
    public List<Guid> ConVersionExigida { get; } = [];

    public void ExigirMismaVersionAlGuardar(Conversacion conversacion) => ConVersionExigida.Add(conversacion.Id);

    /// <summary>Conversaciones cuya versión se pidió comparar y renovar al guardar.</summary>
    public List<Guid> ConVersionRenovada { get; } = [];

    public void RenovarVersionAlGuardar(Conversacion conversacion) => ConVersionRenovada.Add(conversacion.Id);

    /// <summary>Conversaciones de las que se pidió guardar solo lo añadido, sin comparar su versión.</summary>
    public List<Guid> SoloConLoAnadido { get; } = [];

    public void GuardarSoloLoAnadido(Conversacion conversacion) => SoloConLoAnadido.Add(conversacion.Id);

    public Task<bool> BloquearSiConservaTitularAsync(Conversacion conversacion, CancellationToken cancellationToken = default) =>
        Task.FromResult(Conversaciones.Any(c => c.Id == conversacion.Id && c.ClienteId == conversacion.ClienteId
            && c.EmpresaId == conversacion.EmpresaId && c.Estado != EstadoConversacion.Cerrada));

    /// <summary>Conversaciones que se pidió bloquear y renovar por su Id, sin mirar el titular.</summary>
    public List<Guid> Bloqueadas { get; } = [];

    public Task<bool> BloquearYRenovarVersionAsync(Guid conversacionId, CancellationToken cancellationToken = default)
    {
        Bloqueadas.Add(conversacionId);
        return Task.FromResult(Conversaciones.Any(c => c.Id == conversacionId));
    }

    /// <summary>Fechas a las que se pidió adelantar la del último mensaje.</summary>
    public List<DateTime> FechasAdelantadas { get; } = [];

    public Task AdelantarFechaUltimoMensajeAsync(Guid conversacionId, DateTime fechaUtc, CancellationToken cancellationToken = default)
    {
        FechasAdelantadas.Add(fechaUtc);
        return Task.CompletedTask;
    }

    /// <summary>Como la base real, que no ve lo agregado hasta confirmar; por defecto se ve al momento.</summary>
    public bool NoVeLoSinConfirmar { get; init; }

    private readonly HashSet<Guid> _sinConfirmar = [];

    /// <summary>Como EF: la fila se busca en la «base», pero si el circuito ya la tenía rastreada devuelve esa instancia.</summary>
    public Task<Conversacion?> ObtenerPorHiloExternoAsync(
        Guid conexionIntegracionId, string hiloExternoId, CancellationToken cancellationToken = default)
    {
        var guardada = Conversaciones.FirstOrDefault(
            c => c.ConexionIntegracionId == conexionIntegracionId && c.HiloExternoId == hiloExternoId
                 && c.Estado != EstadoConversacion.Cerrada && !_sinConfirmar.Contains(c.Id));
        return Task.FromResult(guardada is not null && _rastreadas.TryGetValue(guardada.Id, out var rastreada) ? rastreada : guardada);
    }

    /// <summary>Como la tabla real, confirmada al momento: sobrevive a un guardado fallido de la unidad de trabajo.</summary>
    public Dictionary<(Guid ConexionId, string Remitente), DateTime> ReservasAcuse { get; } = [];

    public bool FallaReservaAcuse { get; set; }

    public Task<bool> ReservarAcuseAsync(
        Guid tenantId, Guid conexionIntegracionId, string remitente, DateTime ahoraUtc, TimeSpan intervalo,
        CancellationToken cancellationToken = default)
    {
        if (FallaReservaAcuse)
            throw new InvalidOperationException("Reserva no disponible.");

        var clave = (conexionIntegracionId, remitente.Trim().ToLowerInvariant());
        if (ReservasAcuse.TryGetValue(clave, out var anterior) && anterior >= ahoraUtc - intervalo)
            return Task.FromResult(false);

        ReservasAcuse[clave] = ahoraUtc;
        return Task.FromResult(true);
    }

    /// <summary>Un elemento por cada archivo que falta.</summary>
    public List<Mensaje> ConArchivosSinGuardar { get; } = [];
    public bool FallaConsultaDeArchivosSinGuardar { get; set; }

    public void AvisarDeArchivosSinGuardar(Mensaje mensaje, int cuantos) => ConArchivosSinGuardar.AddRange(Enumerable.Repeat(mensaje, cuantos));

    public Task<(Conversacion Conversacion, Mensaje Mensaje, IReadOnlyList<EntidadConTenant> Avisos)?> ObtenerConArchivosSinGuardarAsync(
        string mensajeExternoId, CancellationToken cancellationToken = default)
    {
        if (FallaConsultaDeArchivosSinGuardar)
            throw new InvalidOperationException("Fallo al consultar los archivos pendientes.");
        var avisos = ConArchivosSinGuardar.Where(m => m.MensajeExternoId == mensajeExternoId).ToList();
        return Task.FromResult<(Conversacion, Mensaje, IReadOnlyList<EntidadConTenant>)?>(avisos.Count == 0
            ? null
            : (Conversaciones.Single(c => c.Id == avisos[0].ConversacionId), avisos[0],
                [.. avisos.Select(m => new EventoConversacion(m.ConversacionId, TipoEventoConversacion.AdjuntosSinGuardar, m.Id, m.FechaUtc))]));
    }

    public void RetirarAvisos(IEnumerable<EntidadConTenant> avisos)
    {
        foreach (var aviso in avisos.Cast<EventoConversacion>())
        {
            var correos = aviso.Tipo == TipoEventoConversacion.AdjuntosSinGuardar ? ConArchivosSinGuardar : SinCompletar;
            correos.Remove(correos.First(m => m.Id == aviso.ReferenciaId));
        }
    }

    public List<Mensaje> SinCompletar { get; } = [];

    public void AvisarDeCorreoSinCompletar(Mensaje mensaje) => SinCompletar.Add(mensaje);

    public Task<(Conversacion Conversacion, Mensaje Mensaje, IReadOnlyList<EntidadConTenant> Avisos)?> ObtenerConCorreoSinCompletarAsync(
        string mensajeExternoId, CancellationToken cancellationToken = default) =>
        Task.FromResult<(Conversacion, Mensaje, IReadOnlyList<EntidadConTenant>)?>(SinCompletar.FirstOrDefault(m => m.MensajeExternoId == mensajeExternoId) is not { } mensaje ? null : (
            Conversaciones.Single(c => c.Id == mensaje.ConversacionId), mensaje,
            [new EventoConversacion(mensaje.ConversacionId, TipoEventoConversacion.CorreoSinCompletar, mensaje.Id, mensaje.FechaUtc)]));

    public Task<bool> ExisteMensajeExternoAsync(Guid conexionIntegracionId, string mensajeExternoId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Conversaciones
            .Where(c => c.ConexionIntegracionId == conexionIntegracionId)
            .SelectMany(c => c.Mensajes)
            .Any(m => m.MensajeExternoId == mensajeExternoId));

    public Task<IReadOnlySet<string>> ObtenerMensajesExternosExistentesAsync(
        Guid conexionIntegracionId, IReadOnlyCollection<string> mensajeExternoIds, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlySet<string>>(Conversaciones
            .Where(c => c.ConexionIntegracionId == conexionIntegracionId)
            .SelectMany(c => c.Mensajes)
            .Where(m => m.MensajeExternoId != null && mensajeExternoIds.Contains(m.MensajeExternoId))
            .Select(m => m.MensajeExternoId!)
            .ToHashSet(StringComparer.Ordinal));

    public Task<Conversacion?> ObtenerAbiertaPorTelefonoAsync(
        Guid conexionIntegracionId, string telefonoContacto, CancellationToken cancellationToken = default) =>
        Task.FromResult(Conversaciones
            .Where(c => c.Canal == CanalConversacion.WhatsApp
                        && c.ConexionIntegracionId == conexionIntegracionId
                        && c.TelefonoContacto == telefonoContacto
                        && c.Estado != EstadoConversacion.Cerrada)
            .OrderByDescending(c => c.FechaUltimoMensajeUtc)
            .FirstOrDefault());

    public Task<Mensaje?> ObtenerMensajePorExternoIdAsync(Guid conexionIntegracionId, string mensajeExternoId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Conversaciones
            .Where(c => c.ConexionIntegracionId == conexionIntegracionId)
            .SelectMany(c => c.Mensajes)
            .FirstOrDefault(m => m.MensajeExternoId == mensajeExternoId));

    public Task<IReadOnlyDictionary<Guid, int>> ContarWhatsAppVivasPorEjecutivoAsync(
        IReadOnlyCollection<Guid> ejecutivoIds, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<Guid, int>>(Conversaciones
            .Where(c => c.Canal == CanalConversacion.WhatsApp
                        && TransicionesEstadoConversacion.EsVivo(c.Estado)
                        && c.EjecutivoAsignadoId is { } id && ejecutivoIds.Contains(id))
            .GroupBy(c => c.EjecutivoAsignadoId!.Value)
            .ToDictionary(g => g.Key, g => g.Count()));

    public Task<IReadOnlyList<Conversacion>> ObtenerAbiertasPorClienteAsync(
        Guid clienteId, Guid excluirConversacionId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<Conversacion>>(Conversaciones
            .Where(c => c.ClienteId == clienteId && c.Id != excluirConversacionId
                        && TransicionesEstadoConversacion.EsVivo(c.Estado))
            .OrderByDescending(c => c.FechaUltimoMensajeUtc)
            .ToList());

    /// <summary>Como el repositorio real, una conversación agregada cuenta como cambio sin guardar. Nadie la retira al guardar.</summary>
    public bool LoAgregadoQuedaPendiente { get; init; }

    public void Agregar(Conversacion conversacion)
    {
        Conversaciones.Add(conversacion);
        if (LoAgregadoQuedaPendiente)
            ConCambiosPendientes.Add(conversacion.Id);
        if (NoVeLoSinConfirmar)
            _sinConfirmar.Add(conversacion.Id);
    }
}
