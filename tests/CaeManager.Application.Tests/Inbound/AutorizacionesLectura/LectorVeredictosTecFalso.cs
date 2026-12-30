using CaeManager.Application.Inbound.AutorizacionesLectura;

namespace CaeManager.Application.Tests.Inbound.AutorizacionesLectura;

/// <summary>
/// Lo que devolvería <c>app_inbound_tec_veredictos()</c> bajo el contexto firmado del Tenant TEC (el aislamiento real lo mide
/// <c>VeredictosTecBajoRuntimeTests</c>, solo en CI). Con <see cref="Prohibido"/>, cualquier llamada lanza: así se fija que
/// quien no debe leer veredictos no los lee.
/// </summary>
internal sealed class LectorVeredictosTecFalso : ILectorVeredictosTec
{
    public Dictionary<(Guid Contrato, Guid Documento), IReadOnlyList<Guid>> GeneralesAdmitidos { get; } = [];
    public bool DevuelveCoberturaPorEquivalencia { get; set; }
    public Dictionary<(Guid Contrato, Guid Documento), IReadOnlyList<Guid>> Coberturas { get; } = [];
    public HashSet<(Guid Contrato, Guid Documento)> Reservadas { get; } = [];
    public List<VeredictoTecDto> Filas { get; } = [];
    public Dictionary<Guid, Guid?> Anteriores { get; } = [];

    public async Task<IReadOnlyList<VeredictoConEnlaceTec>> VeredictosConEnlacesAsync(CancellationToken cancellationToken = default) =>
        (await VeredictosAsync(cancellationToken))
            .Select(v => new VeredictoConEnlaceTec(v, Anteriores.GetValueOrDefault(v.DocumentoOrigenId))
            {
                GeneralesAdmitidos = GeneralesAdmitidos.GetValueOrDefault((v.ContratoAccesoId, v.DocumentoOrigenId)) ?? [],
                RequisitosPorEquivalencia = Coberturas.GetValueOrDefault((v.ContratoAccesoId, v.DocumentoOrigenId)) ?? [],
                EquivalenciaReservada = Reservadas.Contains((v.ContratoAccesoId, v.DocumentoOrigenId)),
                Baja = Bajas.GetValueOrDefault(v.DocumentoOrigenId)
            }).ToList();

    public Dictionary<Guid, OriginalDeBajaTec> Bajas { get; } = [];

    public bool Prohibido { get; init; }

    public int Llamadas { get; private set; }

    public Task<IReadOnlyList<VeredictoTecDto>> VeredictosAsync(CancellationToken cancellationToken = default)
    {
        if (Prohibido)
            throw new InvalidOperationException("Esta ruta no debe leer los veredictos del Tenant TCE.");
        Llamadas++;
        return Task.FromResult<IReadOnlyList<VeredictoTecDto>>(Filas.ToList());
    }
}
