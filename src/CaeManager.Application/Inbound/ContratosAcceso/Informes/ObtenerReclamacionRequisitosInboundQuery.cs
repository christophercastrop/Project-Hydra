using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Informes;

/// <summary>
/// Cuántos días antes de caducar se avisa de un requisito que sigue al día (Chris, 2026-11-25, Q19 y Q20). El valor es el número de
/// días que faltan hasta el vencimiento.
/// </summary>
public enum OlaAvisoVencimientoInbound
{
    Dias30 = 30,
    Dias15 = 15,
    Dias7 = 7,
}

/// <summary>
/// Un requisito obligatorio que no está al día, o que lo está solo por su tolerancia, de la Empresa contratista o de uno de sus
/// Trabajadores en un contrato de acceso. <see cref="Causa"/> y <see cref="Vencimiento"/> van vacíos cuando el tipo revela salud:
/// no se dice por qué un certificado de aptitud no acredita ni si está vencido (como «Aptos hoy», art. 9 RGPD).
/// </summary>
public record RequisitoPendienteDto(
    Guid ContratoAccesoId, Guid CentroId, Guid TipoDocumentoId, string Requisito, SujetoDelRequisitoInbound Sujeto,
    Guid? TrabajadorOrigenId, string? Trabajador, bool EnTolerancia, CausaNoAptitudInbound? Causa, DateOnly? Vencimiento);

/// <summary>Un requisito al día cuya vigencia vence exactamente dentro de 30, 15 o 7 días.</summary>
public record AvisoVencimientoDto(
    Guid ContratoAccesoId, Guid CentroId, Guid TipoDocumentoId, string Requisito, SujetoDelRequisitoInbound Sujeto,
    Guid? TrabajadorOrigenId, string? Trabajador, OlaAvisoVencimientoInbound Ola, DateOnly Vencimiento);

/// <summary>
/// Lo que hay que reclamar a una Empresa contratista. Sin contacto: el modelo no tiene un contacto de reclamación de la Empresa
/// contratista legible desde el Tenant TCE (ver <see cref="ObtenerReclamacionRequisitosInboundQueryHandler"/>); quien envía
/// resuelve el destinatario con <see cref="EmpresaContratistaId"/>.
/// </summary>
public record ReclamacionEmpresaContratistaDto(
    Guid EmpresaContratistaId, string EmpresaContratista, IReadOnlyList<RequisitoPendienteDto> Pendientes,
    IReadOnlyList<AvisoVencimientoDto> Avisos);

/// <summary>Lo que el Gestor CAE tiene que reclamar en el día de negocio de la petición, agrupado por Empresa contratista.</summary>
public record ReclamacionRequisitosInboundDto(IReadOnlyList<ReclamacionEmpresaContratistaDto> EmpresasContratistas)
{
    public static ReclamacionRequisitosInboundDto Vacio { get; } = new([]);
}

/// <summary>
/// Selector de la reclamación diaria de requisitos Inbound (IN-52a): para el Tenant TCE del contexto y un día de negocio
/// (<paramref name="Dia"/>; sin él, hoy), qué hay que reclamar a cada Empresa contratista. No envía nada ni recuerda qué se
/// reclamó: el envío y la programación diaria son de Comunicaciones. <paramref name="Dia"/> sirve para ver o programar un día de
/// hoy en adelante: el valorador lee las evidencias tal como están ahora, así que para un día pasado no reconstruye lo que
/// entonces se habría reclamado.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerReclamacionRequisitosInboundQuery(DateOnly? Dia = null) : IRequest<ReclamacionRequisitosInboundDto>;

/// <summary>
/// <b>Qué entra.</b> Con el mismo valorador que «Aptos hoy», la portería y el informe de cumplimiento
/// (<see cref="ValoradorRequisitoInbound"/>), solo requisitos obligatorios (activos, que bloquean el acceso; vehículo y máquina
/// fuera). (1) Pendientes: los que no están al día, incluido un documento subido sin veredicto del Gestor CAE, y los que están
/// al día solo por su tolerancia (vencidos, marcados <c>EnTolerancia</c>). (2) Avisos: los al día cuyo vencimiento cae
/// exactamente dentro de 30, 15 o 7 días; a 29 o 16 no se avisa. Un requisito sale como mucho en una ola por día. Un opcional no
/// sale nunca.
///
/// <para>
/// <b>Autorización.</b> Como el informe: <see cref="CapacidadInbound.ValidarInbound"/>, actor del lado de gestión y recorte por
/// Asignación de Cartera (Centros y Clientes empresariales que ve), y el Tenant del contexto con su RLS. Sin ellas, vacío.
/// </para>
///
/// <para>
/// <b>Huecos declarados.</b> (1) Contacto: no hay en el modelo un contacto de reclamación de la Empresa contratista que el Tenant
/// TCE pueda leer (el contacto de reclamación es de la Delegación de Empresa, del Tenant de la contratista, y el Usuario del portal
/// pertenece a ese otro Tenant): solo se devuelve su <c>EmpresaId</c>. (2) Sin «No aplica» persistido (B-16). (3) La unidad es el
/// requisito por sujeto y contrato de acceso, como el informe: la misma Empresa con dos contratos puede repetir un requisito; quien
/// envía agrupa. (4) Un Trabajador sin evidencia en un contrato no aparece (hueco 1 de «Aptos hoy»). (5) Si el tipo revela salud, un
/// Pendiente no lleva ni la causa ni el vencimiento (decisión conservadora). Un Aviso de ese tipo sí lleva el vencimiento: solo hay
/// un Apto vigente y «Aptos hoy» ya lo publica.
/// </para>
/// </summary>
public class ObtenerReclamacionRequisitosInboundQueryHandler(
    IContratosAccesoQueryContext contratosContext,
    IEvidenciasInboundQueryContext evidenciasContext,
    IPlantillasRequisitosQueryContext plantillasContext,
    ITiposDocumentoQueryContext tiposContext,
    IEmpresasQueryContext empresasContext,
    IAlcanceDatosService alcanceDatos,
    IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerReclamacionRequisitosInboundQuery, ReclamacionRequisitosInboundDto>
{
    private static readonly int[] OlasEnDias = [30, 15, 7];

    public async Task<ReclamacionRequisitosInboundDto> Handle(
        ObtenerReclamacionRequisitosInboundQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken))
            return ReclamacionRequisitosInboundDto.Vacio;
        if (!await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return ReclamacionRequisitosInboundDto.Vacio;

        var hoy = request.Dia ?? DiaDeNegocio.Hoy();
        var pendientes = new List<(Guid EmpresaId, RequisitoPendienteDto Fila)>();
        var avisos = new List<(Guid EmpresaId, AvisoVencimientoDto Fila)>();
        foreach (var centroId in await ValoracionCumplimientoInbound.CentrosDelUniversoAsync(contratosContext, alcanceDatos, hoy, cancellationToken))
        {
            var contratos = await ValoracionCumplimientoInbound.ValorarCentroAsync(
                contratosContext, evidenciasContext, plantillasContext, tiposContext, alcanceDatos, centroId, hoy, cancellationToken);
            foreach (var (contrato, requisitos) in contratos)
            {
                foreach (var r in requisitos)
                {
                    var resultado = r.Valorado.Resultado;
                    if (resultado.Estado == EstadoAptitudInbound.Apto)
                    {
                        // Una ola por requisito y día: el vencimiento cae exactamente a 30, 15 o 7 días.
                        if (resultado.Vencimiento is { } vence && OlasEnDias.Contains(vence.DayNumber - hoy.DayNumber))
                        {
                            avisos.Add((contrato.EmpresaContratistaId, new AvisoVencimientoDto(
                                contrato.Id, contrato.CentroId, r.TipoDocumentoId, r.Valorado.Nombre, r.Valorado.Sujeto,
                                r.TrabajadorOrigenId, r.TrabajadorNombre, (OlaAvisoVencimientoInbound)(vence.DayNumber - hoy.DayNumber), vence)));
                        }
                    }
                    else
                    {
                        pendientes.Add((contrato.EmpresaContratistaId, new RequisitoPendienteDto(
                            contrato.Id, contrato.CentroId, r.TipoDocumentoId, r.Valorado.Nombre, r.Valorado.Sujeto,
                            r.TrabajadorOrigenId, r.TrabajadorNombre, resultado.Estado == EstadoAptitudInbound.EnTolerancia,
                            r.Valorado.RevelaSalud ? null : resultado.Causa, r.Valorado.RevelaSalud ? null : resultado.Vencimiento)));
                    }
                }
            }
        }

        var empresaIds = pendientes.Select(p => p.EmpresaId).Concat(avisos.Select(a => a.EmpresaId)).Distinct().ToList();
        if (empresaIds.Count == 0)
            return ReclamacionRequisitosInboundDto.Vacio;

        var nombres = await empresasContext.Empresas
            .Where(e => empresaIds.Contains(e.Id))
            .Select(e => new { e.Id, e.RazonSocial })
            .ToDictionaryAsync(e => e.Id, e => e.RazonSocial, cancellationToken);
        var empresas = empresaIds
            .Select(id => new ReclamacionEmpresaContratistaDto(
                id, nombres.GetValueOrDefault(id) ?? string.Empty,
                pendientes.Where(p => p.EmpresaId == id).Select(p => p.Fila)
                    .OrderBy(f => f.Requisito, StringComparer.CurrentCultureIgnoreCase).ThenBy(f => f.Trabajador).ThenBy(f => f.ContratoAccesoId).ToList(),
                avisos.Where(a => a.EmpresaId == id).Select(a => a.Fila)
                    .OrderBy(f => f.Vencimiento).ThenBy(f => f.Requisito, StringComparer.CurrentCultureIgnoreCase).ThenBy(f => f.Trabajador)
                    .ThenBy(f => f.ContratoAccesoId).ToList()))
            .OrderBy(e => e.EmpresaContratista, StringComparer.CurrentCultureIgnoreCase).ThenBy(e => e.EmpresaContratistaId)
            .ToList();
        return new ReclamacionRequisitosInboundDto(empresas);
    }
}
