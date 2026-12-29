namespace CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;

/// <summary>Datos del Perfil del Trabajador usados al preparar la simulación, sin convenio ni versión.</summary>
public record PerfilInboundDto(
    Guid TrabajadorId,
    string CodigoPuesto,
    IReadOnlyList<string> CodigosActividades,
    IReadOnlyList<string> CodigosRiesgos);
