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

internal sealed record ParticipacionValoradaInbound(Guid EmpresaContratistaId, IReadOnlyList<RequisitoDeSujetoInbound> Requisitos);

/// <summary>
/// Recorrido por Centro que comparten el informe de cumplimiento (IN-53a), el selector de reclamación (IN-52a) y las
/// caducidades (IN-42). Cada llamador indica si exige asignación confirmada y vigente. El recorrido resuelve el universo de
/// Centros, el recorte por Asignación de Cartera y, por cada contrato visible, el valor de cada requisito por sujeto. Es una capa
/// fina sobre <see cref="ValoradorRequisitoInbound"/>: no decide qué se exige ni qué está al día (eso lo hacen
/// <see cref="ValoradorRequisitoInbound.ExigidosAsync"/>, <see cref="ExigenciasDelCentro.De"/> y
/// <see cref="ValoradorRequisitoInbound.Evaluar"/>, los mismos que la aptitud), solo lo recorre y conserva el tipo y el sujeto de
/// cada resultado. No autoriza nada: quien lo usa comprueba antes la capacidad y que el actor opere del lado de gestión.
/// </summary>
internal static class ValoracionCumplimientoInbound
{
    /// <summary>
    /// Centros candidatos visibles por Asignación de Cartera. Basta un vínculo en las participaciones del contrato activo y
    /// vigente. La vigencia de la participación se comprueba al cargar los contratos que cuentan en cada Centro.
    /// </summary>
    public static Task<List<Guid>> CentrosDelInformeAsync(
        IContratosAccesoQueryContext contratosContext, IAlcanceDatosService alcanceDatos, DateOnly hoy, CancellationToken cancellationToken) =>
        CentrosVisiblesAsync(contratosContext.ContratosAcceso.Where(c => c.Participaciones.Any(p => p.TenantContratistaId != null)),
            alcanceDatos, hoy, cancellationToken);

    // La reclamación y las caducidades siguen valorando el contrato completo con su vínculo de compatibilidad.
    public static Task<List<Guid>> CentrosDelUniversoAsync(
        IContratosAccesoQueryContext contratosContext, IAlcanceDatosService alcanceDatos, DateOnly hoy, CancellationToken cancellationToken) =>
        CentrosVisiblesAsync(contratosContext.ContratosAcceso.Where(c => c.TenantContratistaId != null),
            alcanceDatos, hoy, cancellationToken);

    private static async Task<List<Guid>> CentrosVisiblesAsync(
        IQueryable<ContratoAcceso> vinculados, IAlcanceDatosService alcanceDatos, DateOnly hoy, CancellationToken cancellationToken)
    {
        // Sin lecturas con seguimiento: el DbContext del circuito vive mucho y no refrescaría un veredicto de otra sesión.
        var centroIds = await vinculados.AsNoTracking()
            .Where(c => c.Estado == EstadoContratoAcceso.Activo)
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
        Guid centroId, DateOnly hoy, bool soloTrabajadoresConfirmados, CancellationToken cancellationToken)
    {
        var datos = await CargarCentroAsync(
            contratosContext, evidenciasContext, plantillasContext, tiposContext, alcanceDatos, centroId, hoy,
            soloTrabajadoresConfirmados, cancellationToken);
        if (datos is null)
            return [];

        return datos.Contratos.Select(contrato => new ContratoValoradoInbound(
            contrato, ValorarSujetos(datos, contrato, datos.Evidencias[contrato.Id], hoy))).ToList();
    }

    /// <summary>
    /// El informe cuenta una vez por participación vigente, incluso si al Tenant TEC le faltan todas las evidencias de Empresa.
    /// Como en la aptitud, solo acreditan las evidencias propias de ese Tenant TEC dentro del contrato.
    /// </summary>
    public static async Task<List<ParticipacionValoradaInbound>> ValorarPorParticipacionAsync(
        IContratosAccesoQueryContext contratosContext, IEvidenciasInboundQueryContext evidenciasContext,
        IPlantillasRequisitosQueryContext plantillasContext, ITiposDocumentoQueryContext tiposContext, IAlcanceDatosService alcanceDatos,
        Guid centroId, DateOnly hoy, bool soloTrabajadoresConfirmados, CancellationToken cancellationToken)
    {
        var datos = await CargarCentroAsync(
            contratosContext, evidenciasContext, plantillasContext, tiposContext, alcanceDatos, centroId, hoy,
            soloTrabajadoresConfirmados, cancellationToken);
        if (datos is null)
            return [];

        var resultado = new List<ParticipacionValoradaInbound>();
        foreach (var contrato in datos.Contratos)
        {
            var porTenantTec = datos.Evidencias[contrato.Id].ToLookup(e => e.TenantOrigenId);
            foreach (var participacion in contrato.Participaciones)
            {
                if (participacion.TenantContratistaId is not { } tenantTecId
                    || contrato.ParticipacionVigenteDe(tenantTecId, hoy)?.Id != participacion.Id)
                    continue;

                resultado.Add(new ParticipacionValoradaInbound(
                    participacion.EmpresaContratistaId, ValorarSujetos(datos, contrato, porTenantTec[tenantTecId], hoy)));
            }
        }

        return resultado;
    }

    private sealed record DatosCentro(
        IReadOnlyList<ContratoAcceso> Contratos, ILookup<Guid, EvidenciaInbound> Evidencias,
        ILookup<Guid, EvidenciaInbound> NoAptosDelCentro, ExigenciasDelCentro Exigencias);

    private static async Task<DatosCentro?> CargarCentroAsync(
        IContratosAccesoQueryContext contratosContext, IEvidenciasInboundQueryContext evidenciasContext,
        IPlantillasRequisitosQueryContext plantillasContext, ITiposDocumentoQueryContext tiposContext, IAlcanceDatosService alcanceDatos,
        Guid centroId, DateOnly hoy, bool soloTrabajadoresConfirmados, CancellationToken cancellationToken)
    {
        var datos = await CargarCentroAsync(
            contratosContext, evidenciasContext, plantillasContext, tiposContext, alcanceDatos, centroId, hoy, cancellationToken);
        if (datos is null)
            return [];

        return datos.Contratos.Select(contrato => new ContratoValoradoInbound(
            contrato, ValorarSujetos(datos, contrato, datos.Evidencias[contrato.Id], hoy))).ToList();
    }

    /// <summary>
    /// El informe cuenta una vez por participación vigente, incluso si al Tenant TEC le faltan todas las evidencias de Empresa.
    /// Como en la aptitud, solo acreditan las evidencias propias de ese Tenant TEC dentro del contrato.
    /// </summary>
    public static async Task<List<ParticipacionValoradaInbound>> ValorarPorParticipacionAsync(
        IContratosAccesoQueryContext contratosContext, IEvidenciasInboundQueryContext evidenciasContext,
        IPlantillasRequisitosQueryContext plantillasContext, ITiposDocumentoQueryContext tiposContext, IAlcanceDatosService alcanceDatos,
        Guid centroId, DateOnly hoy, CancellationToken cancellationToken)
    {
        var datos = await CargarCentroAsync(
            contratosContext, evidenciasContext, plantillasContext, tiposContext, alcanceDatos, centroId, hoy, cancellationToken);
        if (datos is null)
            return [];

        var resultado = new List<ParticipacionValoradaInbound>();
        foreach (var contrato in datos.Contratos)
        {
            var porTenantTec = datos.Evidencias[contrato.Id].ToLookup(e => e.TenantOrigenId);
            foreach (var participacion in contrato.Participaciones)
            {
                if (participacion.TenantContratistaId is not { } tenantTecId
                    || contrato.ParticipacionVigenteDe(tenantTecId, hoy)?.Id != participacion.Id)
                    continue;

                resultado.Add(new ParticipacionValoradaInbound(
                    participacion.EmpresaContratistaId, ValorarSujetos(datos, contrato, porTenantTec[tenantTecId], hoy)));
            }
        }

        return resultado;
    }

    private sealed record DatosCentro(
        IReadOnlyList<ContratoAcceso> Contratos, ILookup<Guid, EvidenciaInbound> Evidencias,
        ILookup<Guid, EvidenciaInbound> NoAptosDelCentro, ExigenciasDelCentro Exigencias);

    private static async Task<DatosCentro?> CargarCentroAsync(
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
            return null;

        var contratoIds = contratos.Select(c => c.Id).ToList();
        var evidenciasDelCentro = await evidenciasContext.EvidenciasInbound.AsNoTracking()
            .Where(e => contratoIds.Contains(e.ContratoAccesoId))
            .ToListAsync(cancellationToken);
        var noAptosDelCentro = await ValoradorRequisitoInbound.NoAptosDelCentroAsync(
            contratosContext, evidenciasContext, centroId, candidatos, evidenciasDelCentro, null,
            contrato => ContratoAccesoAutorizacion.VisibleAsync(contrato.ClienteEmpresarialId, alcanceDatos, cancellationToken),
            cancellationToken);
        var evidencias = soloTrabajadoresConfirmados
            ? await ValoradorRequisitoInbound.FiltrarTrabajadoresConfirmadosAsync(
                contratosContext, evidenciasDelCentro, centroId, null, cancellationToken)
            : evidenciasDelCentro;

        // Lo mismo que la aptitud: las capas que alcanzan a cada contrato (Centro, su Cliente empresarial, sus Actividades y sus
        // riesgos Validados), el país de la Empresa contratista, sus ajustes, sus «No aplica» y sus equivalencias, resueltas por
        // contrato y sujeto en el valorador (B-15). Un requisito con «No aplica» vigente en todos sus niveles sale del valorador
        // Apto y marcado (DECISION_LOG 2026-11-26, «Como cumplido»).
        var exigencias = await ValoradorRequisitoInbound.ExigidosAsync(
            contratosContext, plantillasContext, tiposContext, centroId, contratos, hoy, ignorarInicioDelContrato: false,
            cancellationToken);

        return new DatosCentro(contratos, evidencias.ToLookup(e => e.ContratoAccesoId), noAptosDelCentro, exigencias);
    }

    private static List<RequisitoDeSujetoInbound> ValorarSujetos(
        DatosCentro datos, ContratoAcceso contrato, IEnumerable<EvidenciaInbound> evidencias, DateOnly hoy)
    {
        var requisitos = Valorar(
            datos.Exigencias.De(contrato, EntidadRequisito.Empresa, null), evidencias.Where(e => e.TrabajadorOrigenId is null).ToList(), hoy,
            SujetoDelRequisitoInbound.EmpresaContratista, null, null);
        foreach (var porTrabajador in evidencias.Where(e => e.TrabajadorOrigenId is not null).GroupBy(e => e.TrabajadorOrigenId!.Value))
        {
            // Como el gate: lo propio del contrato más los «No apto» Aceptados de los demás contratos del Centro.
            var propias = porTrabajador.ToList();
            var ajenas = datos.NoAptosDelCentro[porTrabajador.Key].Where(e => e.ContratoAccesoId != contrato.Id).ToList();
            var nombre = propias.OrderBy(e => e.Id).First().SujetoNombre;
            requisitos.AddRange(Valorar(
                datos.Exigencias.De(contrato, EntidadRequisito.Trabajador, porTrabajador.Key), propias.Concat(ajenas).ToList(), hoy,
                SujetoDelRequisitoInbound.Trabajador, porTrabajador.Key, nombre, ajenas.Select(e => e.Id).ToHashSet()));
        }

        return requisitos;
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
