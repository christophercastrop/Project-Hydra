using CaeManager.Application.Inbound.ContratosAcceso.Queries.CentrosInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Web.Features.Inbound.CentroInbound;
using MediatR;

namespace CaeManager.Web.Features.Inbound.Validacion;

/// <summary>
/// La cola reducida a un Trabajador en un Centro: sus documentos en los contratos de acceso de ese Centro y, si lo que le
/// bloquea es un requisito de su Empresa contratista, los de esa Empresa. Solo recorta filas que la cola ya autorizó.
/// </summary>
public sealed record FiltroPersonaEnCentro(
    Guid TrabajadorId, IReadOnlySet<Guid> ContratosDelCentro, IReadOnlySet<Guid> ContratosDeSuEmpresa)
{
    /// <summary>Un identificador que no corresponde a nadie visible: no deja pasar ninguna fila.</summary>
    public static FiltroPersonaEnCentro Ninguno { get; } = new(Guid.Empty, new HashSet<Guid>(), new HashSet<Guid>());

    public bool Incluye(DocumentoPorValidar documento) => documento.TrabajadorId is { } trabajador
        ? trabajador == TrabajadorId && ContratosDelCentro.Contains(documento.ContratoAccesoId)
        : ContratosDeSuEmpresa.Contains(documento.ContratoAccesoId);
}

/// <summary>El filtro con los nombres para decirlo en pantalla. Sin nombres, los identificadores no eran de nadie visible.</summary>
/// <param name="Empresa">Solo si entran además los documentos de la Empresa contratista.</param>
public sealed record PersonaEnCentro(FiltroPersonaEnCentro Filtro, string? Trabajador = null, string? Centro = null, string? Empresa = null)
{
    public static PersonaEnCentro Desconocida { get; } = new(FiltroPersonaEnCentro.Ninguno);
}

public interface IPersonaEnCentroPorValidar
{
    /// <summary>Devuelve null si la lectura no está disponible: la pantalla lo dice como error, no como «no hay documentos».</summary>
    Task<PersonaEnCentro?> ResolverAsync(string? centro, string? trabajador, CancellationToken cancellationToken = default);
}

/// <summary>
/// Los nombres salen de «Aptos hoy» del Centro, que aplica su propia autorización; la dirección solo lleva identificadores.
/// </summary>
public sealed class PersonaEnCentroPorValidar(IMediator mediator, IAptosHoyDelCentro aptosHoy) : IPersonaEnCentroPorValidar
{
    public async Task<PersonaEnCentro?> ResolverAsync(
        string? centro, string? trabajador, CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(centro, out var centroId) || !Guid.TryParse(trabajador, out var trabajadorId))
            return PersonaEnCentro.Desconocida;

        var ficha = await mediator.Send(new ObtenerCentroInboundPorIdQuery(centroId), cancellationToken);
        if (ficha is null)
            return PersonaEnCentro.Desconocida;

        var aptos = await aptosHoy.ObtenerAsync(centroId, cancellationToken);
        if (aptos is null)
            return null;

        // Sin proyección completa no se filtra por nadie: es la misma condición del enlace que trae aquí.
        if (aptos.FirstOrDefault(a => a.TrabajadorId == trabajadorId) is not { ConRequisito: true } fila)
            return PersonaEnCentro.Desconocida;

        var contratos = await mediator.Send(new ObtenerContratosAccesoQuery(centroId), cancellationToken);
        var deLaEmpresa = new HashSet<Guid>();
        if (fila.BloqueaLaEmpresaContratista && fila.EmpresasContratistaIds is [var empresa, ..])
            // Solo donde es la Empresa contratista del contrato: la cola trae los documentos de esa, no los de las demás Participaciones.
            deLaEmpresa = contratos.Where(c => c.EmpresaContratistaId == empresa)
                .Select(c => c.Id).ToHashSet();

        return new PersonaEnCentro(
            new FiltroPersonaEnCentro(trabajadorId, contratos.Select(c => c.Id).ToHashSet(), deLaEmpresa),
            fila.Nombre, ficha.Nombre, deLaEmpresa.Count > 0 ? fila.EmpresaContratista : null);
    }
}
