using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;

namespace CaeManager.Application.Inbound.ContratosAcceso;

/// <summary>Contratos afectados por la edición general o la retirada de una plantilla del Tenant propietario.</summary>
public static class ContratosDePlantilla
{
    // Vencer no equivale a cerrar. Una ampliación de vigencia puede recuperar las evidencias.
    public static IQueryable<ContratoAcceso> AbiertosDelTenant(IContratosAccesoQueryContext contratos, DateOnly hoy) =>
        contratos.ContratosAcceso.Where(c => c.Estado != EstadoContratoAcceso.Cancelado
            && c.Estado != EstadoContratoAcceso.Rechazado && (c.FechaCierreReal == null || c.FechaCierreReal >= hoy)
            && (c.FechaFin == null || c.FechaFin >= hoy
                || c.FechaCierreReal == null && (c.Estado == EstadoContratoAcceso.Activo
                    || c.Estado == EstadoContratoAcceso.Suspendido || c.Estado == EstadoContratoAcceso.PendienteDeConfirmar)));

    public static IQueryable<ContratoAcceso> Abiertos(
        IContratosAccesoQueryContext contratos, PlantillaRequisitos plantilla, DateOnly hoy)
    {
        var abiertos = AbiertosDelTenant(contratos, hoy);
        return plantilla.Tipo switch
        {
            TipoPlantillaRequisitos.DeCentro => abiertos.Where(c => c.CentroId == plantilla.CentroId),
            TipoPlantillaRequisitos.ExigenciasClienteEmpresarial => abiertos.Where(c => c.ClienteEmpresarialId == plantilla.ClienteEmpresarialId),
            // Una sola fila por contrato aunque haya varios tramos de la actividad.
            TipoPlantillaRequisitos.PorActividad => abiertos.Join(
                contratos.ActividadesContrato.Where(a => a.ActividadId == plantilla.ActividadId
                    && !(a.CerradaEnUtc != null && a.VigenteHasta == null) && (a.VigenteHasta == null || a.VigenteHasta >= hoy))
                    .Select(a => a.ContratoAccesoId).Distinct(),
                c => c.Id, id => id, (c, _) => c),
            TipoPlantillaRequisitos.PorRiesgo => abiertos.Join(
                contratos.RiesgosContrato.Where(r => r.Validado && r.RiesgoId == plantilla.RiesgoId)
                    .Select(r => r.ContratoAccesoId).Distinct(),
                c => c.Id, id => id, (c, _) => c),
            _ => throw new InvalidOperationException("La plantilla no admite una edición general.")
        };
    }
}
