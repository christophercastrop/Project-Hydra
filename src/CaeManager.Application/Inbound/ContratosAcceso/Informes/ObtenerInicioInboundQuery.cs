using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ContarAsignacionesPendientes;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Informes;

/// <summary>IN-35. Lectura interactiva. La cola deja la misma traza en el Tenant propietario que abrir su listado.</summary>
[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerInicioInboundQuery : IRequest<InicioInboundDto?>;

/// <summary>Los valores nulos significan que el contador no está disponible. Cada autorización cuenta en su Centro.</summary>
public sealed record InicioInboundDto(DateOnly Dia, int? DocumentosPorValidar, ReclamacionesInicioInboundDto? Reclamaciones,
    int AutorizacionesHoy, int? AsignacionesPorConfirmar);

public sealed record ReclamacionesInicioInboundDto(int EmpresasConPendientes, int EmpresasConAvisos,
    int EmpresasDistintas, int ParticipacionesSinValorar);

public sealed class DisponibilidadColaInicioInbound(Func<string?> leer)
{
    public const string Clave = "Inbound:Validacion:Habilitado";
    public bool Habilitada => bool.TryParse(leer(), out var activa) && activa;
}

public sealed class ObtenerInicioInboundQueryHandler(
    IAutorizacionInbound autorizacion, IAlcanceDatosService alcance, IContratosAccesoQueryContext contratos,
    ISender mediador, ITenantActual tenant, ICurrentUserService usuario, IInvalidadorAlcance invalidador,
    DisponibilidadColaInicioInbound disponibilidad) : IRequestHandler<ObtenerInicioInboundQuery, InicioInboundDto?>
{
    public async Task<InicioInboundDto?> Handle(ObtenerInicioInboundQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
            || tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } id || id == Guid.Empty
            || contratos.HayTransaccionAbierta)
            return null;

        invalidador.Invalidar();
        if (!await alcance.OperaDesdeElLadoDeGestionAsync(ct) || !await mediador.Send(new LineaInboundVigenteQuery(), ct))
            return null;

        var dia = DiaDeNegocio.Hoy();
        var clientesEmpresariales = (await ContratoAccesoAutorizacion.CarteraDeClientesEmpresarialesAsync(alcance, ct))?.ToHashSet();
        var centrosVisibles = (await alcance.ObtenerCentroIdsVisiblesAsync(ct))?.ToHashSet();
        var validar = await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, ct);
        var gestionar = await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct);
        int? documentos = null;
        ReclamacionesInicioInboundDto? reclamaciones = null;
        if (validar)
        {
            if (disponibilidad.Habilitada)
                documentos = (await mediador.Send(new ObtenerColaValidacionInboundQuery { SinAntecedentesNiLotes = true }, ct)).Count;

            var listado = await mediador.Send(new ObtenerReclamacionRequisitosInboundQuery(
                Modo: ModoAvisosVencimientoInbound.Proximos30Dias), ct);
            if (listado is null)
                return null;
            var pendientes = listado.EmpresasContratistas.Where(e => e.Pendientes.Count > 0)
                .Select(e => e.EmpresaContratistaId).ToHashSet();
            var avisos = listado.EmpresasContratistas.Where(e => e.Avisos.Count > 0)
                .Select(e => e.EmpresaContratistaId).ToHashSet();
            reclamaciones = new(pendientes.Count, avisos.Count, pendientes.Union(avisos).Count(), listado.ParticipacionesSinValorar);
        }

        var asignaciones = gestionar ? await mediador.Send(new ContarAsignacionesPendientesQuery(), ct) : null;
        var centros = await ValoracionCumplimientoInbound.CentrosDelInformeAsync(contratos, alcance, dia, ct);
        var autorizaciones = 0;
        if (centros.Count > 0)
        {
            var vigentes = await contratos.CentrosVigentes.Where(c => centros.Contains(c)).Distinct().ToListAsync(ct);
            foreach (var centro in vigentes)
            {
                var filas = await mediador.Send(new ObtenerAptosHoyDelCentroQuery(centro) { SoloResumen = true }, ct);
                autorizaciones += filas.Count(f => f.Estado is EstadoAptitudInbound.Apto or EstadoAptitudInbound.EnTolerancia);
            }
        }

        // La cola usa una lectura entre Tenants con traza propia. No envolver las consultas en
        // una transacción común ni publicar un resumen que mezcle sesiones o días de negocio.
        invalidador.Invalidar();
        if (tenant.TenantId != propietario || await usuario.ObtenerUsuarioActualIdAsync() != id
            || !await alcance.OperaDesdeElLadoDeGestionAsync(ct)
            || !MismaCartera(clientesEmpresariales, await ContratoAccesoAutorizacion.CarteraDeClientesEmpresarialesAsync(alcance, ct))
            || !MismaCartera(centrosVisibles, await alcance.ObtenerCentroIdsVisiblesAsync(ct))
            || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
            || validar != await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, ct)
            || gestionar != await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || !await mediador.Send(new LineaInboundVigenteQuery(), ct) || DiaDeNegocio.Hoy() != dia)
            return null;

        return new(dia, disponibilidad.Habilitada ? documentos : null, reclamaciones, autorizaciones, asignaciones);
    }

    private static bool MismaCartera(HashSet<Guid>? inicial, IReadOnlyList<Guid>? actual) =>
        inicial is null ? actual is null : actual is not null && inicial.SetEquals(actual);
}
