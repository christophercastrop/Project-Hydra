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
/// El valor de un requisito obligatorio para un sujeto de un contrato de acceso: la Empresa contratista
/// (<see cref="TrabajadorOrigenId"/> nulo) o uno de sus Trabajadores. <see cref="TipoDocumentoId"/> es el tipo por el que el
/// valorador lo exige (uno por tipo, B-15a); <see cref="TiposPorNivel"/>, por cada nivel que lo exige y en su orden, los tipos con
/// los que el valorador acepta una evidencia para ese nivel: el del requisito y las equivalencias activas que apuntan a ese nivel
/// (<see cref="ResolucionRequisitosPorCapas"/>). Los tipos no se juntan entre niveles: el valorador valora cada nivel con los suyos
/// y se queda con el peor, así que un tipo equivalente de un nivel no acredita otro nivel que no lo admite.
/// </summary>
internal sealed record RequisitoDeSujetoInbound(
    Guid TipoDocumentoId, Guid? TrabajadorOrigenId, string? TrabajadorNombre, RequisitoValorado Valorado,
    IReadOnlyList<IReadOnlySet<Guid>> TiposPorNivel)
{
    /// <summary>
    /// IN-D7: lo subido sin validar cubre el requisito si cada nivel que lo exige tiene algo subido de un tipo de ese nivel
    /// (<paramref name="subidoDelTipo"/> dice si hay una entrada pendiente de veredicto de ese tipo para este contrato y este
    /// sujeto). Si un nivel no tiene nada suyo subido, ese nivel seguiría sin acreditar tras el veredicto y el requisito se reclama.
    /// Sin niveles («No aplica» en todos) no lo cubre nada: el valorador ya lo da por cumplido.
    /// </summary>
    public bool LoCubreLoSubidoSinValidar(Func<Guid, bool> subidoDelTipo) =>
        TiposPorNivel.Count > 0 && TiposPorNivel.All(tipos => tipos.Any(subidoDelTipo));
}

/// <summary>Un contrato de acceso visible que cuenta en el Centro, con el valor de todos sus requisitos obligatorios.</summary>
internal sealed record ContratoValoradoInbound(ContratoAcceso Contrato, IReadOnlyList<RequisitoDeSujetoInbound> Requisitos);

/// <summary>
/// Recorrido por Centro que comparten el informe de cumplimiento (IN-53a) y el selector de reclamación (IN-52a): el universo de
/// Centros, el recorte por Asignación de Cartera y, por cada contrato visible, el valor de cada requisito por sujeto. Es una capa
/// fina sobre <see cref="ValoradorRequisitoInbound"/>: no decide qué se exige ni qué está al día (eso lo hacen
/// <see cref="ValoradorRequisitoInbound.ExigidosAsync"/>, <see cref="ExigenciasDelCentro.De"/> y
/// <see cref="ValoradorRequisitoInbound.Evaluar"/>, los mismos que la aptitud), solo lo recorre y conserva el tipo y el sujeto de
/// cada resultado. No autoriza nada: quien lo usa comprueba antes la capacidad y que el actor opere del lado de gestión.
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
    /// Los contratos del Centro que cuentan en <paramref name="hoy"/> y que el actor ve (Cliente empresarial dentro de su cartera),
    /// con el valor de sus requisitos según el valorador. Vacío si ninguno es visible.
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
        // Lo mismo que la aptitud: las capas que alcanzan a cada contrato (Centro, su Cliente empresarial, sus Actividades y sus
        // riesgos Validados), el país de la Empresa contratista, sus ajustes, sus «No aplica» y sus equivalencias, resueltas por
        // contrato y sujeto en el valorador (B-15). Un requisito con «No aplica» vigente en todos sus niveles sale del valorador
        // Apto y marcado (DECISION_LOG 2026-11-26, «Como cumplido»).
        var exigencias = await ValoradorRequisitoInbound.ExigidosAsync(
            contratosContext, plantillasContext, tiposContext, centroId, contratos, hoy, ignorarInicioDelContrato: false,
            cancellationToken);

        var resultado = new List<ContratoValoradoInbound>();
        foreach (var contrato in contratos)
        {
            var delContrato = evidencias.Where(e => e.ContratoAccesoId == contrato.Id).ToList();
            var requisitos = Valorar(
                exigencias.De(contrato, EntidadRequisito.Empresa, null), delContrato.Where(e => e.TrabajadorOrigenId is null).ToList(), hoy,
                SujetoDelRequisitoInbound.EmpresaContratista, null, null);
            foreach (var porTrabajador in delContrato.Where(e => e.TrabajadorOrigenId is not null).GroupBy(e => e.TrabajadorOrigenId!.Value))
            {
                // Como el gate: lo propio del contrato más los «No apto» Aceptados de los demás contratos del Centro.
                var propias = porTrabajador.ToList();
                var ajenas = noAptosDelCentro[porTrabajador.Key].Where(e => e.ContratoAccesoId != contrato.Id).ToList();
                var nombre = propias.OrderBy(e => e.Id).First().SujetoNombre;
                requisitos.AddRange(Valorar(
                    exigencias.De(contrato, EntidadRequisito.Trabajador, porTrabajador.Key), propias.Concat(ajenas).ToList(), hoy,
                    SujetoDelRequisitoInbound.Trabajador, porTrabajador.Key, nombre, ajenas.Select(e => e.Id).ToHashSet()));
            }

            resultado.Add(new ContratoValoradoInbound(contrato, requisitos));
        }

        return resultado;
    }

    /// <summary>
    /// Al día es lo que el gate deja pasar: Apto o dentro de su tolerancia (Q-10). Un requisito con «No aplica» vigente en todos
    /// sus niveles sale del valorador Apto, así que cuenta al día.
    /// </summary>
    public static bool AlDia(RequisitoValorado evaluado) => evaluado.Resultado.Estado != EstadoAptitudInbound.NoApto;

    /// <summary>
    /// Evalúa con el valorador y pega a cada resultado su tipo, su sujeto y los tipos de cada nivel.
    /// <see cref="ValoradorRequisitoInbound.Evaluar"/> devuelve un resultado por requisito exigido y en su orden; si no devuelve
    /// tantos como exigidos, se falla en vez de emparejar mal o perder requisitos en silencio.
    /// </summary>
    private static List<RequisitoDeSujetoInbound> Valorar(
        IReadOnlyList<RequisitoExigido> exigidos, IReadOnlyList<EvidenciaInbound> delSujeto, DateOnly hoy,
        SujetoDelRequisitoInbound sujeto, Guid? trabajadorId, string? trabajadorNombre, IReadOnlySet<Guid>? ajenas = null)
    {
        var valorados = ValoradorRequisitoInbound.Evaluar(exigidos, delSujeto, hoy, sujeto, ajenas);
        if (valorados.Count != exigidos.Count)
        {
            throw new InvalidOperationException(
                $"El valorador devolvió {valorados.Count} resultados para {exigidos.Count} requisitos exigidos.");
        }

        return exigidos
            .Select((exigido, i) => new RequisitoDeSujetoInbound(
                exigido.TipoDocumentoId, trabajadorId, trabajadorNombre, valorados[i],
                exigido.Niveles.Select(IReadOnlySet<Guid> (n) => n.Tipos).ToList()))
            .ToList();
    }
}
