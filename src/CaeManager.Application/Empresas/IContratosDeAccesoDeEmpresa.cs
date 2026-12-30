namespace CaeManager.Application.Empresas;

/// <summary>
/// Puerto del Núcleo que implementa Inbound: los contratos de acceso que una Empresa sostiene, para enseñar qué accesos se cortan
/// antes de darla de baja (<c>ObtenerEfectoBajaEmpresasQuery</c>).
/// </summary>
public interface IContratosDeAccesoDeEmpresa
{
    /// <summary>
    /// Los contratos de acceso sin terminar en los que participa alguna de esas Empresas, por nombre de Centro. Solo describe los que
    /// la persona puede ver en Inbound; de los demás dice que existen, porque la baja los afecta igual.
    /// </summary>
    Task<ContratosDeAccesoDeEmpresas> ListarSinTerminarAsync(
        IReadOnlyCollection<Guid> empresaIds, CancellationToken cancellationToken = default);
}

/// <param name="HayOcultos">Hay otros que la persona no puede ver.</param>
public sealed record ContratosDeAccesoDeEmpresas(IReadOnlyList<ContratoDeAccesoDeEmpresa> Visibles, bool HayOcultos);

/// <param name="Nombre">El del contrato, si lo tiene.</param>
/// <param name="SoloComoSubcontratada">Participa a través de otra Empresa y sin vínculo propio ni de sus descendientes con un
/// Tenant TEC. La portería aún puede reconocer por CIF a la empleadora de un Trabajador asignado desde otro Tenant TEC.</param>
public sealed record ContratoDeAccesoDeEmpresa(
    Guid Id, Guid CentroId, string Centro, string? Nombre, DateOnly FechaInicio, bool SoloComoSubcontratada);
