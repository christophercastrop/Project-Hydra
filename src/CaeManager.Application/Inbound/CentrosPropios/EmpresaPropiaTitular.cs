using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Domain.Common;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.CentrosPropios;

/// <summary>
/// La Empresa propia del Tenant activo como titular de sus Centros de Trabajo (DECISION_LOG, 2026-12-20; issue 748): en el
/// alta de Inbound no se pide Cliente empresarial ni se crea uno ficticio. La resuelve siempre el servidor.
/// </summary>
internal static class EmpresaPropiaTitular
{
    /// <summary>
    /// La Empresa propia activa del Tenant actual, o <c>null</c> si no hay exactamente una (D-P11 permite una sola, pero no hay
    /// índice único: con varias no se elige por la persona) o si el actor no puede gestionar contratos de acceso con ella.
    /// Esta última es la misma autoridad que usa el alta del contrato (<see cref="ContratoAccesoAutorizacion.GestionableAsync"/>):
    /// nadie crea un Centro que después no podría elegir, y la cartera de nadie se amplía. Además exige una cartera sin recorte:
    /// quien trabaja con una Asignación de Cartera no crea Centros propios, aunque su cartera incluya la Empresa propia.
    /// </summary>
    internal static async Task<Guid?> ResolverAsync(
        IEmpresasQueryContext empresas, ITenantActual tenantActual, IAlcanceDatosService alcance, CancellationToken cancellationToken)
    {
        if (tenantActual.TenantId is not { } tenantId)
            return null;

        var propias = await empresas.Empresas
            .Where(e => e.TenantId == tenantId && e.EsPropia && !e.EstaEliminado)
            .Select(e => e.Id)
            .Take(2)
            .ToListAsync(cancellationToken);

        return propias is [var unica]
            && await ContratoAccesoAutorizacion.GestionableAsync(unica, alcance, cancellationToken)
            && await ContratoAccesoAutorizacion.CarteraDeClientesEmpresarialesAsync(alcance, cancellationToken) is null
            ? unica
            : null;
    }
}

public static class CentroPropioErrores
{
    public static readonly Error SinEmpresaPropia = Error.Crear(
        "CentroPropio.SinEmpresaPropia",
        "No hemos podido identificar la empresa de tu organización. Revísala en tu organización antes de crear el centro.");

    public static readonly Error NoDisponible = Error.Crear(
        "CentroPropio.NoDisponible",
        "Crear centros propios todavía no está disponible para tu organización.");

    public static readonly Error NombreDuplicado = Error.Crear(
        "CentroPropio.NombreDuplicado", "Tu organización ya tiene un centro con este nombre.");
}