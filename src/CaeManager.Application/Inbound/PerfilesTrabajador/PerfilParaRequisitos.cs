using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.CatalogoBase;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.PerfilesTrabajador;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.PerfilesTrabajador;

/// <summary>Lectura de hoy trazada, con consentimiento y asignación confirmada en el Centro del contrato.
/// El Tenant propietario de la declaración procede de la lectura autorizada. No se acepta desde la pantalla.</summary>
public interface ILecturaPerfilAsignado
{
    Task<DeclaracionAsignada?> LeerAsync(Guid contratoId, Guid trabajadorId, CancellationToken ct);
}

public sealed record DeclaracionAsignada(Guid TenantTceId, Guid ContratoId, Guid TenantOrigenId, DateOnly Dia, PerfilInboundDto Perfil);

/// <summary>La consulta y el cálculo comparten el Perfil ya resuelto. Nunca se añade una plantilla individual
/// a las capas comunes del contrato. Una incidencia de catálogo impide emitir un cálculo incompleto.</summary>
internal sealed record PerfilParaRequisitos(PerfilLeidoParaSimulacion Efectivo, long OrdenAlta, DateOnly Dia)
{
    internal async Task<IReadOnlyList<RequisitoEfectivo>> CalcularAsync(IEnumerable<RequisitoEnCapa> comunes,
        TipoContratacion? modalidad, IPlantillasRequisitosQueryContext contexto, IEnumerable<ExcepcionRequisito> excepciones,
        IEnumerable<EquivalenciaDocumental> equivalencias, IEnumerable<AjusteRequisitoContrato> ajustes, CancellationToken ct)
    {
        var plantillas = await PlantillasQueAlcanzanContrato.Individuales(contexto.PlantillasRequisitos, Efectivo)
            .AsNoTracking().Include(p => p.Requisitos).ToListAsync(ct);
        return ResolucionRequisitosPorCapas.SimularParaTrabajador(comunes, Efectivo.TenantTceId, Efectivo.ContratoAccesoId,
            OrdenAlta, Efectivo.TenantTecId, Efectivo.TrabajadorId, modalidad, Dia, Efectivo, [], plantillas,
            excepciones, equivalencias, ajustes);
    }
}

internal sealed class ConsultarPerfilParaRequisitos(
    IAutorizacionInbound autorizacion, IContratosAccesoQueryContext contratos, IAlcanceDatosService cartera,
    ICurrentUserService usuario, ILecturaPerfilAsignado lectura, ICorreccionPerfilTrabajadorRepository correcciones,
    ICatalogoBaseQueryContext catalogo, TimeProvider reloj)
{
    internal async Task<PerfilParaRequisitos?> ConsultarAsync(Guid contratoId, Guid trabajadorId, CancellationToken ct)
    {
        if (trabajadorId == Guid.Empty || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct))
            return null;

        var legibles = await LecturaInboundAutoridad.LegiblesAsync(contratos.ContratosAcceso, cartera, usuario, ct);
        var contrato = await legibles.Where(c => c.Id == contratoId)
            .Select(c => new { c.TenantId, c.OrdenAltaRequisitos }).SingleOrDefaultAsync(ct);
        if (contrato is null)
            return null;

        var fila = await lectura.LeerAsync(contratoId, trabajadorId, ct);
        if (fila is null || fila.TenantTceId != contrato.TenantId || fila.ContratoId != contratoId
            || fila.Perfil.TrabajadorId != trabajadorId || fila.Dia != DiaDeNegocio.Hoy(reloj))
            return null;

        var origen = fila.TenantOrigenId;
        if (origen == Guid.Empty || origen == contrato.TenantId)
            return null;
        var correccion = await correcciones.ObtenerVigenteAsync(contratoId, origen, trabajadorId, fila.Dia, ct);
        if (correccion is not null && correccion.TenantId == contrato.TenantId && correccion.ContratoAccesoId == contratoId
            && correccion.TenantOrigenId == origen && correccion.TrabajadorOrigenId == trabajadorId && correccion.VigenteDesde <= fila.Dia)
            return new(new(contrato.TenantId, contratoId, origen, trabajadorId, correccion.PuestoId,
                correccion.ActividadIds, correccion.RiesgoIds), contrato.OrdenAltaRequisitos, fila.Dia);

        var preparado = await new PrepararPerfilParaSimulacion(catalogo)
            .DesdeTceAsync(contrato.TenantId, contratoId, origen, trabajadorId, fila.Perfil, ct);
        if (preparado.Perfil is null)
            throw new InvalidOperationException("No se pudo resolver el Perfil del Trabajador en el catálogo.");
        return new(preparado.Perfil, contrato.OrdenAltaRequisitos, fila.Dia);
    }
}
