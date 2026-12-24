using CaeManager.Web.Features.Inbound.TenantTec.Servicios;

namespace CaeManager.Web.Features.Inbound.TenantTec.Pages;

public partial class Requerimientos
{
    /// <summary>Separa «nada coincide con los filtros» de «no hay requerimientos».</summary>
    private bool HayFiltrosActivos => _busqueda.Length > 0 || _filtroCliente.Length > 0 || _filtroEmpresa.Length > 0 || _filtroEntidad.Length > 0
        || _filtroCentro.Length > 0 || _filtroVigencia.Length > 0 || !string.IsNullOrEmpty(_estado);

    /// <summary>Orden de la lista: lo que hay que corregir, lo vencido, lo que vence antes, lo que falta por subir y el resto.</summary>
    private static int Urgencia(RequerimientoTec r) =>
        r.Estado is EstadoRequerimientoTec.Rechazado or EstadoRequerimientoTec.Incompleto || r.RevisionParaElPago is not null
            || r.Sustituta?.Estado is EstadoRequerimientoTec.Rechazado or EstadoRequerimientoTec.Incompleto ? 0
        : r.Vigencia is VigenciaRequerimientoTec.Vencido or VigenciaRequerimientoTec.VencidoEnTolerancia ? 1
        : r.Vigencia is VigenciaRequerimientoTec.Urgente or VigenciaRequerimientoTec.Proximo ? 2
        : r.Estado == EstadoRequerimientoTec.PendienteDeSubir ? 3
        : 4;

    /// <summary>Entre lo vencido y lo que vence pronto, la fecha más antigua primero; en lo demás no ordena.</summary>
    private static DateOnly FechaQueApremia(RequerimientoTec r) =>
        Urgencia(r) is 1 or 2 && r.Hasta is { } hasta ? hasta : DateOnly.MaxValue;
}
