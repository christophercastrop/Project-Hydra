using CaeManager.Application.DocumentosIa;
using CaeManager.Domain.Common;
using CaeManager.Domain.DocumentosIa;

namespace CaeManager.Application.Tests.DocumentosIa;

/// <summary>Reserva sobre el repositorio falso, que hace de base de datos. Con <see cref="Limite"/>, no cabe otra lectura.</summary>
public class ReservaLecturasIaFalsa(AuditoriaExtraccionIaRepositorioFalso auditorias) : IReservaLecturasIa
{
    public ReservaLecturasIaFalsa() : this(new AuditoriaExtraccionIaRepositorioFalso()) { }

    public Error? Limite { get; set; }
    public Exception? FalloAlCompletar { get; set; }
    public int Reservas { get; private set; }
    public List<AuditoriaExtraccionIa> Auditorias => auditorias.Auditorias;

    public Task<Result<Guid>> ReservarAsync(string hashSha256, string tipoEsperado, Guid? documentoId, CancellationToken cancellationToken = default)
    {
        if (Limite is { } limite)
            return Task.FromResult(Result.Fallo<Guid>(limite));

        Reservas++;
        var reserva = AuditoriaExtraccionIa.Reservar(hashSha256, tipoEsperado, documentoId);
        auditorias.Agregar(reserva);
        return Task.FromResult(Result.Exito(reserva.Id));
    }

    public Task<Result> ComprobarCupoAsync(string hashSha256, Guid? documentoId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Limite is { } limite ? Result.Fallo(limite) : Result.Exito());

    public Task CompletarAsync(Guid auditoriaId, DesenlaceLecturaIa desenlace, CancellationToken cancellationToken = default)
    {
        if (FalloAlCompletar is { } fallo)
            return Task.FromException(fallo);

        cancellationToken.ThrowIfCancellationRequested();
        auditorias.Auditorias.Single(a => a.Id == auditoriaId).Completar(desenlace);
        return Task.CompletedTask;
    }

    public Task<Error?> LimiteDelDocumentoAsync(Guid documentoId, CancellationToken cancellationToken = default) => Task.FromResult(Limite);
}
