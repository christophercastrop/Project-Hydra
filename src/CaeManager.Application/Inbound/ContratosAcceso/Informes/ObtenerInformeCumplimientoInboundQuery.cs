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
using CaeManager.Domain.Inbound.EvidenciasInbound;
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

/// <summary>El cumplimiento de una Empresa contratista en un Centro (sus contratos de acceso que cuentan en él y que el actor ve).</summary>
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
/// el Tenant del contexto y su RLS y la Asignación de Cartera del actor, nunca una coordenada que llegue en la petición.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerInformeCumplimientoInboundQuery : IRequest<InformeCumplimientoInboundDto>;

/// <summary>
/// <b>Qué es «al día».</b> No hay un segundo criterio: usa <see cref="ValoradorRequisitoInbound"/>, el mismo que «Aptos hoy» y
/// la portería. Cuentan solo los requisitos obligatorios, que son los activos que bloquean el acceso en el Centro (plantilla del
/// Centro y exigencias del Cliente empresarial de cada contrato, nunca las de otro Cliente empresarial del mismo Centro, CA-1;
/// los de vehículo o máquina no entran); un opcional nunca cuenta como no al día.
/// Al día es Apto o dentro de su tolerancia (como el gate de acceso); un documento sin veredicto del Gestor CAE o rechazado no
/// está al día. Universo de contratos: el del gate, Activos y vigentes hoy con alguna participación vigente y vinculada con
/// su Tenant TEC (IN-44, parte 2c1).
///
/// <para>
/// <b>Autorización.</b> Pide <see cref="CapacidadInbound.ValidarInbound"/> (el Gestor CAE: el informe lleva el recuento por
/// requisito de lo que valida) y que el actor opere del lado de gestión; si no, informe vacío sin decir cuál falla. Recorta por
/// Asignación de Cartera como «Aptos hoy»: solo los Centros que el actor ve (<c>ObtenerCentroIdsVisiblesAsync</c>) y solo los
/// contratos de los Clientes empresariales que ve (<see cref="ContratoAccesoAutorizacion.VisibleAsync"/>); los «No apto» ajenos
/// solo cuentan de contratos visibles. Además, el Tenant del contexto y su RLS.
/// </para>
///
/// <para>
/// <b>Huecos declarados.</b> (1) Sin «No aplica»: no hay excepción persistida (B-16); cuando exista, un «No aplica» vigente
/// contará como cumplido. (2) Un Trabajador sin ninguna evidencia en un contrato no cuenta (hueco 1 de «Aptos hoy»). (3) Hereda
/// los huecos del gate: no hay resolución por capas ni se evalúa la máscara de contratación ni <c>SePideA</c>. (4) La unidad es el
/// requisito por sujeto y por contrato de acceso: dos contratos de la misma Empresa contratista en un Centro cuentan dos veces el
/// mismo requisito. Dentro de un contrato, un mismo tipo de documento exigido por dos plantillas (Centro y Cliente empresarial) cuenta
/// una vez, con el peor resultado, como el gate (basta que uno bloquee). (5) Dentro de un contrato que cuenta, el recuento no
/// separa por Tenant TEC ni pide a cada uno su participación vigente (<c>ContratoAcceso.ParticipacionVigenteDe</c>), como sí
/// hace el gate: junta las evidencias del contrato y las atribuye a <c>ContratoAcceso.EmpresaContratistaId</c>. Hoy no cambia
/// nada, porque solo la participación de esa Empresa contratista admite vínculo y solo se registran evidencias del Tenant TEC
/// del contrato. Se cierra en #116, antes de que otro comando vincule más participaciones.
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
        var centrosVisibles = await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken);
        if (centrosVisibles is not null)
            centroIds = centroIds.Where(centrosVisibles.Contains).ToList();
        if (centroIds.Count == 0)
            return InformeCumplimientoInboundDto.Vacio;

        var porCentro = new List<(Guid CentroId, Dictionary<Guid, RecuentoCumplimientoInbound> PorEmpresa)>();
        foreach (var centroId in centroIds)
        {
            var porEmpresa = await RecontarCentroAsync(centroId, hoy, cancellationToken);
            // Un Centro sin ningún contrato visible para el actor no aparece (ni su nombre).
            if (porEmpresa.Count > 0)
                porCentro.Add((centroId, porEmpresa));
        }

        if (porCentro.Count == 0)
            return InformeCumplimientoInboundDto.Vacio;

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
        var candidatos = await ValoradorRequisitoInbound.ContratosQueCuentanAsync(contratosContext, centroId, hoy, cancellationToken);
        var contratos = new List<ContratoAcceso>();
        foreach (var contrato in candidatos)
        {
            if (await ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, cancellationToken))
                contratos.Add(contrato);
        }

        if (contratos.Count == 0)
            return [];

        var contratoIds = contratos.Select(c => c.Id).ToList();
        var evidencias = await evidenciasContext.EvidenciasInbound.AsNoTracking()
            .Where(e => contratoIds.Contains(e.ContratoAccesoId))
            .ToListAsync(cancellationToken);
        var noAptosDelCentro = await ValoradorRequisitoInbound.NoAptosDelCentroAsync(
            contratosContext, evidenciasContext, centroId, candidatos, evidencias, null,
            contrato => ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, cancellationToken),
            cancellationToken);
        var exigidos = await ValoradorRequisitoInbound.ExigidosAsync(plantillasContext, tiposContext, centroId, contratos, cancellationToken);

        var porEmpresa = new Dictionary<Guid, RecuentoCumplimientoInbound>();
        foreach (var contrato in contratos)
        {
            // Como el gate (CA-1): a cada contrato solo le cuentan la plantilla del Centro y las exigencias de su Cliente empresarial.
            var exigidosDelContrato = ValoradorRequisitoInbound.DelContrato(exigidos, contrato);
            var deEmpresa = exigidosDelContrato.Where(x => x.Requisito.Entidad == EntidadRequisito.Empresa).ToList();
            var deTrabajador = exigidosDelContrato.Where(x => x.Requisito.Entidad == EntidadRequisito.Trabajador).ToList();
            var delContrato = evidencias.Where(e => e.ContratoAccesoId == contrato.Id).ToList();
            var evaluadasEmpresa = EvaluarUnoPorTipo(
                deEmpresa, delContrato.Where(e => e.TrabajadorOrigenId is null).ToList(), hoy, SujetoDelRequisitoInbound.EmpresaContratista);
            var evaluadasTrabajadores = new List<RequisitoValorado>();
            foreach (var porTrabajador in delContrato.Where(e => e.TrabajadorOrigenId is not null).GroupBy(e => e.TrabajadorOrigenId!.Value))
            {
                // Como el gate: lo propio del contrato más los «No apto» Aceptados de los demás contratos del Centro.
                var propias = porTrabajador.ToList();
                var ajenas = noAptosDelCentro[porTrabajador.Key].Where(e => e.ContratoAccesoId != contrato.Id).ToList();
                evaluadasTrabajadores.AddRange(EvaluarUnoPorTipo(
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

    /// <summary>
    /// Un resultado por tipo de documento: si dos plantillas (Centro y Cliente empresarial) piden el mismo tipo, el gate las evalúa
    /// por separado y basta que una bloquee; aquí cuenta el peor, para no contar dos veces el mismo documento.
    /// </summary>
    private static List<RequisitoValorado> EvaluarUnoPorTipo(
        IReadOnlyList<RequisitoExigido> exigidos, IReadOnlyList<EvidenciaInbound> delSujeto, DateOnly hoy, SujetoDelRequisitoInbound sujeto,
        IReadOnlySet<Guid>? ajenas = null) =>
        exigidos
            .GroupBy(x => x.Requisito.TipoDocumentoId)
            .Select(grupo =>
            {
                var valorados = ValoradorRequisitoInbound.Evaluar(grupo.ToList(), delSujeto, hoy, sujeto, ajenas);
                return valorados.FirstOrDefault(v => !AlDia(v)) ?? valorados[0];
            })
            .ToList();

    /// <summary>Al día es lo que el gate deja pasar: Apto o dentro de su tolerancia (Q-10).</summary>
    private static bool AlDia(RequisitoValorado evaluado) => evaluado.Resultado.Estado != EstadoAptitudInbound.NoApto;
}
