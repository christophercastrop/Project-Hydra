using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Informes;

/// <summary>
/// Cuántos requisitos están al día y cuántos no, de la Empresa contratista y de sus Trabajadores. La unidad es un requisito
/// exigido a un sujeto en un contrato de acceso: un requisito de Empresa cuenta una vez por contrato, y uno de Trabajador una
/// vez por cada Trabajador con alguna evidencia en ese contrato.
/// </summary>
public record RecuentoCumplimientoInbound(
    int RequisitosEmpresaAlDia, int RequisitosEmpresaNoAlDia, int RequisitosTrabajadorAlDia, int RequisitosTrabajadorNoAlDia)
{
    public static RecuentoCumplimientoInbound Cero { get; } = new(0, 0, 0, 0);

    public int TotalAlDia => RequisitosEmpresaAlDia + RequisitosTrabajadorAlDia;

    public int TotalNoAlDia => RequisitosEmpresaNoAlDia + RequisitosTrabajadorNoAlDia;

    public RecuentoCumplimientoInbound Sumar(RecuentoCumplimientoInbound otro) => new(
        RequisitosEmpresaAlDia + otro.RequisitosEmpresaAlDia, RequisitosEmpresaNoAlDia + otro.RequisitosEmpresaNoAlDia,
        RequisitosTrabajadorAlDia + otro.RequisitosTrabajadorAlDia, RequisitosTrabajadorNoAlDia + otro.RequisitosTrabajadorNoAlDia);
}

/// <summary>El cumplimiento de una Empresa contratista en un Centro (todos sus contratos de acceso que cuentan en él).</summary>
public record CumplimientoEmpresaContratistaDto(Guid EmpresaContratistaId, string EmpresaContratista, RecuentoCumplimientoInbound Recuento);

/// <summary>El cumplimiento de un Centro, por Empresa contratista, con su total.</summary>
public record CumplimientoCentroDto(
    Guid CentroId, string Centro, IReadOnlyList<CumplimientoEmpresaContratistaDto> EmpresasContratistas, RecuentoCumplimientoInbound Total);

/// <summary>El informe de cumplimiento documental, por Centro y por Empresa contratista, con el total general.</summary>
public record InformeCumplimientoInboundDto(IReadOnlyList<CumplimientoCentroDto> Centros, RecuentoCumplimientoInbound Total)
{
    public static InformeCumplimientoInboundDto Vacio { get; } = new([], RecuentoCumplimientoInbound.Cero);
}

/// <summary>
/// Informe de cumplimiento documental del Tenant TCE del Gestor CAE (IN-53a): por Centro y por Empresa contratista, cuántos
/// requisitos de la Empresa y de sus Trabajadores están al día y cuántos no, con totales. Sin parámetros: lo que lee lo acota
/// solo el Tenant del contexto y su RLS, nunca una coordenada que llegue en la petición.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerInformeCumplimientoInboundQuery : IRequest<InformeCumplimientoInboundDto>;

/// <summary>
/// <b>Qué es «al día».</b> No hay un segundo criterio: usa <see cref="ValoradorRequisitoInbound"/>, el mismo que «Aptos hoy» y
/// la portería. Cuentan solo los requisitos obligatorios, que son los activos que bloquean el acceso en el Centro (plantilla del
/// Centro y exigencias del Cliente empresarial; los de vehículo o máquina no entran); un opcional nunca cuenta como no al día.
/// Al día es Apto o dentro de su tolerancia (como el gate de acceso); un documento sin veredicto del Gestor CAE o rechazado no
/// está al día. Universo de contratos: Activos, vinculados y vigentes hoy, como el gate.
///
/// <para>
/// <b>Autorización.</b> Pide <see cref="CapacidadInbound.ValidarInbound"/> (el Gestor CAE: el informe lleva el recuento por
/// requisito de lo que valida) y que el actor opere del lado de gestión; si no, informe vacío sin decir cuál falla. No recorta por
/// Asignación de Cartera (decisión de la subcoordinadora de Inbound): lo único que acota es el Tenant del contexto.
/// </para>
///
/// <para>
/// <b>Huecos declarados.</b> (1) Sin «No aplica»: no hay excepción persistida (B-16); cuando exista, un «No aplica» vigente
/// contará como cumplido. (2) Un Trabajador sin ninguna evidencia en un contrato no cuenta (hueco 1 de «Aptos hoy»). (3) Hereda
/// los huecos del gate: no hay resolución por capas ni se evalúa la máscara de contratación ni <c>SePideA</c>.
/// </para>
/// </summary>
public class ObtenerInformeCumplimientoInboundQueryHandler(
    IContratosAccesoQueryContext contratosContext,
    IEvidenciasInboundQueryContext evidenciasContext,
    IPlantillasRequisitosQueryContext plantillasContext,
    ITiposDocumentoQueryContext tiposContext,
    ICentrosQueryContext centrosContext,
    IEmpresasQueryContext empresasContext,
    IAlcanceDatosService alcanceDatos,
    IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ObtenerInformeCumplimientoInboundQuery, InformeCumplimientoInboundDto>
{
    public async Task<InformeCumplimientoInboundDto> Handle(
        ObtenerInformeCumplimientoInboundQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken))
            return InformeCumplimientoInboundDto.Vacio;
        if (!await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return InformeCumplimientoInboundDto.Vacio;

        // Sin lecturas con seguimiento: el DbContext del circuito vive mucho y no refrescaría un veredicto de otra sesión.
        var hoy = DiaDeNegocio.Hoy();
        var centroIds = await contratosContext.ContratosAcceso.AsNoTracking()
            .Where(c => c.Estado == EstadoContratoAcceso.Activo && c.TenantContratistaId != null)
            .Where(ContratoAcceso.EstaVigenteEn(hoy))
            .Select(c => c.CentroId)
            .Distinct()
            .ToListAsync(cancellationToken);
        if (centroIds.Count == 0)
            return InformeCumplimientoInboundDto.Vacio;

        var porCentro = new List<(Guid CentroId, Dictionary<Guid, RecuentoCumplimientoInbound> PorEmpresa)>();
        foreach (var centroId in centroIds)
            porCentro.Add((centroId, await RecontarCentroAsync(centroId, hoy, cancellationToken)));

        var empresaIds = porCentro.SelectMany(c => c.PorEmpresa.Keys).Distinct().ToList();
        var empresas = await empresasContext.Empresas
            .Where(e => empresaIds.Contains(e.Id))
            .Select(e => new { e.Id, e.RazonSocial })
            .ToDictionaryAsync(e => e.Id, e => e.RazonSocial, cancellationToken);
        var nombresCentro = await centrosContext.Centros
            .Where(c => centroIds.Contains(c.Id))
            .Select(c => new { c.Id, c.Nombre })
            .ToDictionaryAsync(c => c.Id, c => c.Nombre, cancellationToken);

        var centros = porCentro
            .Select(c =>
            {
                var filas = c.PorEmpresa
                    .Select(p => new CumplimientoEmpresaContratistaDto(p.Key, empresas.GetValueOrDefault(p.Key) ?? string.Empty, p.Value))
                    .OrderBy(f => f.EmpresaContratista, StringComparer.CurrentCultureIgnoreCase).ThenBy(f => f.EmpresaContratistaId)
                    .ToList();
                return new CumplimientoCentroDto(
                    c.CentroId, nombresCentro.GetValueOrDefault(c.CentroId) ?? string.Empty, filas,
                    filas.Aggregate(RecuentoCumplimientoInbound.Cero, (suma, f) => suma.Sumar(f.Recuento)));
            })
            .OrderBy(c => c.Centro, StringComparer.CurrentCultureIgnoreCase).ThenBy(c => c.CentroId)
            .ToList();
        return new InformeCumplimientoInboundDto(
            centros, centros.Aggregate(RecuentoCumplimientoInbound.Cero, (suma, c) => suma.Sumar(c.Total)));
    }

    /// <summary>El recuento por Empresa contratista de los contratos que cuentan en el Centro.</summary>
    private async Task<Dictionary<Guid, RecuentoCumplimientoInbound>> RecontarCentroAsync(
        Guid centroId, DateOnly hoy, CancellationToken cancellationToken)
    {
        var contratos = await ValoradorRequisitoInbound.ContratosQueCuentanAsync(contratosContext, centroId, hoy, cancellationToken);
        var contratoIds = contratos.Select(c => c.Id).ToList();
        var evidencias = await evidenciasContext.EvidenciasInbound.AsNoTracking()
            .Where(e => contratoIds.Contains(e.ContratoAccesoId))
            .ToListAsync(cancellationToken);
        var noAptosDelCentro = await ValoradorRequisitoInbound.NoAptosDelCentroAsync(
            contratosContext, evidenciasContext, centroId, contratos, evidencias, null, _ => Task.FromResult(true), cancellationToken);
        var exigidos = await ValoradorRequisitoInbound.ExigidosAsync(plantillasContext, tiposContext, centroId, contratos, cancellationToken);
        var deEmpresa = exigidos.Where(x => x.Requisito.Entidad == EntidadRequisito.Empresa).ToList();
        var deTrabajador = exigidos.Where(x => x.Requisito.Entidad == EntidadRequisito.Trabajador).ToList();

        var porEmpresa = new Dictionary<Guid, RecuentoCumplimientoInbound>();
        foreach (var contrato in contratos)
        {
            var delContrato = evidencias.Where(e => e.ContratoAccesoId == contrato.Id).ToList();
            var evaluadasEmpresa = ValoradorRequisitoInbound.Evaluar(
                deEmpresa, delContrato.Where(e => e.TrabajadorOrigenId is null).ToList(), hoy, SujetoDelRequisitoInbound.EmpresaContratista);
            var evaluadasTrabajadores = new List<RequisitoValorado>();
            foreach (var porTrabajador in delContrato.Where(e => e.TrabajadorOrigenId is not null).GroupBy(e => e.TrabajadorOrigenId!.Value))
            {
                // Como el gate: lo propio del contrato más los «No apto» Aceptados de los demás contratos del Centro.
                var propias = porTrabajador.ToList();
                var ajenas = noAptosDelCentro[porTrabajador.Key].Where(e => e.ContratoAccesoId != contrato.Id).ToList();
                evaluadasTrabajadores.AddRange(ValoradorRequisitoInbound.Evaluar(
                    deTrabajador, propias.Concat(ajenas).ToList(), hoy, SujetoDelRequisitoInbound.Trabajador,
                    ajenas.Select(e => e.Id).ToHashSet()));
            }

            // shortcut: sin No aplica persistido, sumarlo cuando exista la excepción de B-16
            var recuento = new RecuentoCumplimientoInbound(
                evaluadasEmpresa.Count(AlDia), evaluadasEmpresa.Count(e => !AlDia(e)),
                evaluadasTrabajadores.Count(AlDia), evaluadasTrabajadores.Count(e => !AlDia(e)));
            porEmpresa[contrato.EmpresaContratistaId] =
                porEmpresa.TryGetValue(contrato.EmpresaContratistaId, out var previo) ? previo.Sumar(recuento) : recuento;
        }

        return porEmpresa;
    }

    /// <summary>Al día es lo que el gate deja pasar: Apto o dentro de su tolerancia (Q-10).</summary>
    private static bool AlDia(RequisitoValorado evaluado) => evaluado.Resultado.Estado != EstadoAptitudInbound.NoApto;
}
