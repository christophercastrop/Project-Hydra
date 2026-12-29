using System.Collections.Concurrent;
using CaeManager.Application.Common;
using CaeManager.Application.DocumentosIa;
using CaeManager.Domain.Common;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CaeManager.Infrastructure.DocumentosIa;

/// <summary>Si ya se avisó hoy de que un Tenant propietario agotó su tope. En memoria y por réplica: tras un reinicio avisa otra vez.</summary>
public sealed class AvisosTopeLecturasIa
{
    private readonly ConcurrentDictionary<Guid, DateOnly> _ultimo = new();

    public bool PrimeraVez(Guid tenantId, DateOnly dia)
    {
        if (_ultimo.TryGetValue(tenantId, out var ultimo) && ultimo == dia)
            return false;

        _ultimo[tenantId] = dia;
        return true;
    }
}

/// <inheritdoc cref="IReservaLecturasIa" />
/// <remarks>
/// En un ámbito de servicios propio, bajo el Tenant de quien llama (al cerrar, el de la reserva): no confirma nada pendiente de
/// su contexto ni se deshace con él. Candado de asesoramiento de transacción, con la misma convención que <see cref="BloqueoEstadoOperativoTenant"/>, que
/// se suelta antes de llamar al proveedor.
/// </remarks>
public sealed class ReservaLecturasIa(
    IServiceScopeFactory ambitos, ITenantActual tenantActual, IOptions<LimitesLecturasIaOptions> opciones,
    AvisosTopeLecturasIa avisos, ILogger<ReservaLecturasIa> logger) : IReservaLecturasIa
{
    private const string Espacio = "app.lecturas_ia:";

    // La fila se cierra en el Tenant en el que se reservó, aunque mientras tanto quien la pidió haya dejado de tenerlo
    // seleccionado. Solo para cerrar esa fila, y solo en esta instancia.
    private readonly ConcurrentDictionary<Guid, Guid> _tenantDeCadaReserva = new();

    public Task<Result<Guid>> ReservarAsync(
        string hashSha256, string tipoEsperado, Guid? documentoId, CancellationToken cancellationToken = default)
    {
        // Fuera del reintento: si no se sabe si la confirmación llegó, repetirla no puede contar la lectura dos veces.
        var reserva = AuditoriaExtraccionIa.Reservar(hashSha256, tipoEsperado, documentoId);
        return EnAmbitoPropioAsync(async (contexto, tenantId) =>
        {
            var limite = await contexto.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                contexto.ChangeTracker.Clear();
                await using var transaccion = await contexto.Database.BeginTransactionAsync(cancellationToken);
                var clave = Espacio + tenantId;
                await contexto.Database.ExecuteSqlAsync(
                    $"SELECT pg_advisory_xact_lock(hashtextextended({clave}, 0))", cancellationToken);

                if (await contexto.AuditoriasExtraccionIa.AnyAsync(a => a.Id == reserva.Id, cancellationToken))
                    return null;

                if (await LimiteAsync(contexto, documentoId, hashSha256, cancellationToken) is { } alcanzado)
                    return alcanzado;

                reserva.Conceder(DateTime.UtcNow);
                contexto.AuditoriasExtraccionIa.Add(reserva);
                await contexto.SaveChangesAsync(cancellationToken);
                await transaccion.CommitAsync(cancellationToken);
                return null;
            });

            if (limite is null)
            {
                _tenantDeCadaReserva[reserva.Id] = tenantId;
                return Result.Exito(reserva.Id);
            }

            RegistrarLimite(tenantId, documentoId, limite);
            return Result.Fallo<Guid>(limite);
        });
    }

    public Task<Result> ComprobarCupoAsync(string hashSha256, Guid? documentoId, CancellationToken cancellationToken = default) =>
        EnAmbitoPropioAsync(async (contexto, tenantId) =>
        {
            if (await LimiteAsync(contexto, documentoId, hashSha256, cancellationToken) is not { } limite)
                return Result.Exito();

            RegistrarLimite(tenantId, documentoId, limite);
            return Result.Fallo(limite);
        });

    private void RegistrarLimite(Guid tenantId, Guid? documentoId, Error limite)
    {
        // Agotado el tope del Tenant, lo dice cada análisis que espera: basta un aviso al día.
        var nivel = limite.Codigo == LimitesLecturasIa.CodigoTenant && !avisos.PrimeraVez(tenantId, DiaDeNegocio.Hoy())
            ? LogLevel.Debug
            : LogLevel.Warning;
        logger.Log(nivel,
            "Lectura con IA no iniciada en el Tenant propietario {TenantId} (documento {DocumentoId}): {Motivo}.",
            tenantId, documentoId, limite.Codigo);
    }

    public async Task CompletarAsync(Guid auditoriaId, DesenlaceLecturaIa desenlace, CancellationToken cancellationToken = default)
    {
        await EnAmbitoPropioAsync(async (contexto, _) =>
        {
            var auditoria = await contexto.AuditoriasExtraccionIa.SingleAsync(a => a.Id == auditoriaId, cancellationToken);
            auditoria.Completar(desenlace);
            return await contexto.SaveChangesAsync(cancellationToken);
        }, _tenantDeCadaReserva.TryGetValue(auditoriaId, out var delReservado) ? delReservado : null);
        _tenantDeCadaReserva.TryRemove(auditoriaId, out _);
    }

    public void Olvidar(Guid auditoriaId) => _tenantDeCadaReserva.TryRemove(auditoriaId, out _);

    public Task<Error?> LimiteDelDocumentoAsync(Guid documentoId, CancellationToken cancellationToken = default) =>
        EnAmbitoPropioAsync((contexto, _) => LimiteDelDocumentoAsync(LecturasEnLaVentana(contexto), documentoId, hashSha256: null, cancellationToken));

    private static IQueryable<AuditoriaExtraccionIa> LecturasEnLaVentana(CaeManagerDbContext contexto)
    {
        var desde = DateTime.UtcNow - LimitesLecturasIaOptions.Ventana;
        return contexto.AuditoriasExtraccionIa
            .Where(AuditoriaExtraccionIa.CuentaComoLectura)
            .Where(a => a.CreadaEnUtc > desde);
    }

    private static async Task<Error?> LimiteDelDocumentoAsync(
        IQueryable<AuditoriaExtraccionIa> lecturas, Guid? documentoId, string? hashSha256, CancellationToken cancellationToken)
    {
        var delMismo = documentoId is { } id
            ? lecturas.Where(a => a.DocumentoId == id)
            : lecturas.Where(a => a.DocumentoId == null && a.HashSha256 == hashSha256);
        return await delMismo.CountAsync(cancellationToken) >= LimitesLecturasIaOptions.MaximoPorDocumento
            ? LimitesLecturasIa.DelDocumento()
            : null;
    }

    private async Task<Error?> LimiteAsync(CaeManagerDbContext contexto, Guid? documentoId, string hashSha256, CancellationToken cancellationToken)
    {
        var lecturas = LecturasEnLaVentana(contexto);
        if (await LimiteDelDocumentoAsync(lecturas, documentoId, hashSha256, cancellationToken) is { } delDocumento)
            return delDocumento;

        return await lecturas.CountAsync(cancellationToken) >= opciones.Value.TopeDiarioPorTenant
            ? LimitesLecturasIa.DelTenant()
            : null;
    }

    private async Task<T> EnAmbitoPropioAsync<T>(
        Func<CaeManagerDbContext, Guid, Task<T>> operacion, Guid? tenantDeLaReserva = null)
    {
        // Sin Tenant no hay a quién contar la lectura, y sin contarla no se hace.
        var tenantId = tenantDeLaReserva ?? tenantActual.TenantId
                       ?? throw new InvalidOperationException("Una lectura con IA exige un Tenant en curso.");

        using var ambito = ambitos.CreateScope();
        using var _ = AmbitoTenantExplicito.Establecer(tenantId);
        return await operacion(ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>(), tenantId);
    }
}
