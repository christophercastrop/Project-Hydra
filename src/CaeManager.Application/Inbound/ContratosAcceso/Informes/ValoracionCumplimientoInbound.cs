using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Informes;

/// <summary>
/// El valor de un requisito obligatorio, ya resuelto «uno por tipo de documento», para un sujeto de un contrato de acceso: la
/// Empresa contratista (<see cref="TrabajadorOrigenId"/> nulo) o uno de sus Trabajadores.
/// </summary>
internal sealed record RequisitoDeSujetoInbound(
    Guid TipoDocumentoId, Guid? TrabajadorOrigenId, string? TrabajadorNombre, RequisitoValorado Valorado);

/// <summary>Un contrato de acceso visible que cuenta en el Centro, con el valor de todos sus requisitos obligatorios.</summary>
internal sealed record ContratoValoradoInbound(ContratoAcceso Contrato, IReadOnlyList<RequisitoDeSujetoInbound> Requisitos);

/// <summary>
/// Universo de contratos y valoración por Centro que comparten el informe de cumplimiento (IN-53a) y el selector de reclamación
/// (IN-52a). Extraído del informe sin cambiar ninguna regla: el universo, el recorte por Asignación de Cartera, los «No apto»
/// ajenos y la deduplicación por tipo (el peor) son los mismos. No autoriza nada: quien lo usa comprueba antes la capacidad y que
/// el actor opere del lado de gestión.
/// </summary>
internal static class ValoracionCumplimientoInbound
{
    /// <summary>
    /// Los Centros con algún contrato Activo, vinculado y vigente en <paramref name="hoy"/>, acotados a los que la Asignación de
    /// Cartera del actor ve.
    /// </summary>
    public static async Task<List<Guid>> CentrosDelUniversoAsync(
        IContratosAccesoQueryContext contratosContext, IAlcanceDatosService alcanceDatos, DateOnly hoy, CancellationToken cancellationToken)
    {
        // Sin lecturas con seguimiento: el DbContext del circuito vive mucho y no refrescaría un veredicto de otra sesión.
        var centroIds = await contratosContext.ContratosAcceso.AsNoTracking()
            .Where(c => c.Estado == EstadoContratoAcceso.Activo && c.TenantContratistaId != null)
            .Where(ContratoAcceso.EstaVigenteEn(hoy))
            .Select(c => c.CentroId)
            .Distinct()
            .ToListAsync(cancellationToken);
        var centrosVisibles = await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken);
        return centrosVisibles is null ? centroIds : centroIds.Where(centrosVisibles.Contains).ToList();
    }

    /// <summary>
    /// Los contratos del Centro que cuentan hoy y que el actor ve (Cliente empresarial dentro de su cartera), con el valor de sus
    /// requisitos. Vacío si ninguno es visible.
    /// </summary>
    public static async Task<List<ContratoValoradoInbound>> ValorarCentroAsync(
        IContratosAccesoQueryContext contratosContext, IEvidenciasInboundQueryContext evidenciasContext,
        IPlantillasRequisitosQueryContext plantillasContext, ITiposDocumentoQueryContext tiposContext, IAlcanceDatosService alcanceDatos,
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
        var deEmpresa = exigidos.Where(x => x.Requisito.Entidad == EntidadRequisito.Empresa).ToList();
        var deTrabajador = exigidos.Where(x => x.Requisito.Entidad == EntidadRequisito.Trabajador).ToList();

        var resultado = new List<ContratoValoradoInbound>();
        foreach (var contrato in contratos)
        {
            var delContrato = evidencias.Where(e => e.ContratoAccesoId == contrato.Id).ToList();
            var requisitos = EvaluarUnoPorTipo(
                deEmpresa, delContrato.Where(e => e.TrabajadorOrigenId is null).ToList(), hoy, SujetoDelRequisitoInbound.EmpresaContratista,
                null, null);
            foreach (var porTrabajador in delContrato.Where(e => e.TrabajadorOrigenId is not null).GroupBy(e => e.TrabajadorOrigenId!.Value))
            {
                // Como el gate: lo propio del contrato más los «No apto» Aceptados de los demás contratos del Centro.
                var propias = porTrabajador.ToList();
                var ajenas = noAptosDelCentro[porTrabajador.Key].Where(e => e.ContratoAccesoId != contrato.Id).ToList();
                var nombre = propias.OrderBy(e => e.Id).First().SujetoNombre;
                requisitos.AddRange(EvaluarUnoPorTipo(
                    deTrabajador, propias.Concat(ajenas).ToList(), hoy, SujetoDelRequisitoInbound.Trabajador, porTrabajador.Key, nombre,
                    ajenas.Select(e => e.Id).ToHashSet()));
            }

            resultado.Add(new ContratoValoradoInbound(contrato, requisitos));
        }

        return resultado;
    }

    /// <summary>Al día es lo que el gate deja pasar: Apto o dentro de su tolerancia (Q-10).</summary>
    public static bool AlDia(RequisitoValorado evaluado) => evaluado.Resultado.Estado != EstadoAptitudInbound.NoApto;

    /// <summary>
    /// Un resultado por tipo de documento: si dos plantillas (Centro y Cliente empresarial) piden el mismo tipo, el gate las evalúa
    /// por separado y basta que una bloquee; aquí cuenta el peor (el que no está al día; entre los que sí, el de vencimiento más
    /// próximo), para no contar dos veces el mismo documento. Para el recuento del informe solo importa si está al día.
    /// </summary>
    private static List<RequisitoDeSujetoInbound> EvaluarUnoPorTipo(
        IReadOnlyList<RequisitoExigido> exigidos, IReadOnlyList<EvidenciaInbound> delSujeto, DateOnly hoy, SujetoDelRequisitoInbound sujeto,
        Guid? trabajadorId, string? trabajadorNombre, IReadOnlySet<Guid>? ajenas = null) =>
        exigidos
            .GroupBy(x => x.Requisito.TipoDocumentoId)
            .Select(grupo =>
            {
                var valorados = ValoradorRequisitoInbound.Evaluar(grupo.ToList(), delSujeto, hoy, sujeto, ajenas);
                var peor = valorados
                    .OrderByDescending(v => v.Resultado.Estado)
                    .ThenBy(v => v.Resultado.Vencimiento ?? DateOnly.MaxValue)
                    .First();
                return new RequisitoDeSujetoInbound(grupo.Key, trabajadorId, trabajadorNombre, peor);
            })
            .ToList();
}
