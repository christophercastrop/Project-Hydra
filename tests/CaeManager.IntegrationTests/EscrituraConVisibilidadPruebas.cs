using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;

namespace CaeManager.IntegrationTests;

/// <summary>
/// La <see cref="EscrituraConVisibilidad"/> real sobre el contexto dado, para las pruebas que no miden el bloqueo del acceso:
/// no retiene nada y no tiene memorias que descartar. Lo que retiene lo mide <c>EscrituraConVisibilidadBajoRlsTests</c>.
/// </summary>
public static class EscrituraConVisibilidadPruebas
{
    public static EscrituraConVisibilidad Sobre(CaeManagerDbContext contexto, IAlcanceDatosService alcance) =>
        new(new TransaccionDeComando(contexto), new SinRetenerNada(), MemoriasDePrueba.Crear(), alcance,
            new ConversacionRepository(contexto), contexto);

    internal sealed class SinRetenerNada : IBloqueoAccesoEfectivo
    {
        public Task<Result<EquipoBloqueado>> BloquearAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Exito(new EquipoBloqueado(null, new HashSet<Guid>())));

        public Task<Result<EquipoBloqueado>> BloquearCuentaAsync(
            Guid usuarioId, Guid tenantOrigenId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Exito(new EquipoBloqueado(usuarioId, new HashSet<Guid> { usuarioId })));
    }
}