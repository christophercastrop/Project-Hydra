using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Trabajadores;

namespace CaeManager.Domain.Inbound.Requisitos;

/// <summary>Un requisito de plantilla con la capa de la que sale (CA-1): la plantilla que lo pide.</summary>
public sealed record RequisitoEnCapa(RequisitoPlantilla Requisito, TipoPlantillaRequisitos Capa);

/// <summary>
/// Un nivel que se exige a un sujeto: el requisito de una capa y los tipos de documento que lo cubren, el suyo y los de sus
/// equivalencias activas (IN-07). Cada nivel se cumple con su propia vigencia, tolerancia y bloqueo (DECISION_LOG 2026-11-14).
/// </summary>
public sealed record NivelExigido(RequisitoPlantilla Requisito, TipoPlantillaRequisitos Capa, IReadOnlySet<Guid> TiposQueLoCubren);

/// <summary>
/// Lo que se pide a un sujeto por un tipo de documento, una sola vez aunque lo pidan varias capas («Cubre N niveles»,
/// DECISION_LOG 2026-11-13). <see cref="Niveles"/> son los que se exigen; <see cref="NivelesNoAplica"/>, los que un «No aplica»
/// vigente quita a ese sujeto. Si todos los niveles tienen «No aplica», el requisito no se pide: <see cref="ResolucionRequisitosPorCapas.Resolver"/>
/// no lo devuelve y <see cref="ResolucionRequisitosPorCapas.ResolverConNoAplica"/> lo devuelve sin niveles.
/// </summary>
public sealed record RequisitoEfectivo(
    EntidadRequisito Entidad, Guid TipoDocumentoId, IReadOnlyList<NivelExigido> Niveles, IReadOnlyList<RequisitoEnCapa> NivelesNoAplica)
{
    public int CubreNiveles => Niveles.Count;

    /// <summary>Bloquea el acceso si lo pide así cualquiera de sus niveles: manda el más exigente (Q13, 2026-11-25).</summary>
    public bool BloqueaAcceso => Niveles.Any(n => n.Requisito.BloqueaAcceso);

    public bool BloqueaPago => Niveles.Any(n => n.Requisito.BloqueaPago);

    /// <summary>
    /// El nivel de origen más exigente de los que se exigen (N1 antes que N2 y N3); sin niveles exigidos, el de los que tienen
    /// «No aplica».
    /// </summary>
    public NivelExigencia NivelOrigen => Niveles.Count > 0
        ? Niveles.Min(n => n.Requisito.NivelOrigen)
        : NivelesNoAplica.Min(n => n.Requisito.NivelOrigen);
}

/// <summary>
/// Resolución por capas de lo que se pide a un sujeto de un contrato de acceso (B-15; CA-1, capas que se resuelven al leer y
/// nunca se copian al contrato). Es pura: recibe las capas que el llamador ya sabe que alcanzan al contrato y no lee nada.
///
/// <para>
/// <b>Reglas.</b>
/// <list type="number">
/// <item>Inclusión: las capas solo suman. Solo cuentan los requisitos activos de la <see cref="EntidadRequisito"/> pedida.</item>
/// <item>Trabajador: el modelo de contratación es el único criterio (#2338, decisión del 2026-11-17); <c>SePideA</c> no se lee.
/// Si no se conoce el modelo, se pide todo (falla cerrado).</item>
/// <item>«No aplica» (<see cref="ExcepcionRequisito"/>): quita el nivel al que apunta si es del contrato, está vigente ese día y es
/// para todos los sujetos o para ese. Nunca quita un N1 (Q-9), aunque la fila exista.</item>
/// <item>«Cubre N niveles»: los niveles que piden el mismo tipo de documento al mismo sujeto forman un solo requisito, que no
/// fusiona sus atributos: cada nivel conserva vigencia, tolerancia, bloqueo y equivalencias, y quien evalúa toma el peor.</item>
/// <item>Equivalencias: una <see cref="EquivalenciaDocumental"/> activa añade su tipo a los que cubren el nivel al que apunta, y
/// solo a ese.</item>
/// </list>
/// </para>
///
/// <para>
/// <b>Capas que todavía no se resuelven</b> (B-15b, tras el esquema): Actividad y riesgos del contrato, país de la Empresa
/// contratista (<c>SePideA</c> en la Empresa) y el ajuste por contrato distinto de «No aplica». El llamador hoy solo pasa las
/// capas del Centro y de las exigencias del Cliente empresarial.
/// </para>
/// </summary>
public static class ResolucionRequisitosPorCapas
{
    public static IReadOnlyList<RequisitoEfectivo> Resolver(
        IEnumerable<RequisitoEnCapa> capas,
        Guid contratoAccesoId,
        IEnumerable<ExcepcionRequisito> excepciones,
        IEnumerable<EquivalenciaDocumental> equivalencias,
        EntidadRequisito entidad,
        Guid? sujetoId,
        TipoContratacion? tipoContratacion,
        DateOnly dia) =>
        ResolverConNoAplica(capas, contratoAccesoId, excepciones, equivalencias, entidad, sujetoId, tipoContratacion, dia)
            .Where(r => r.Niveles.Count > 0)
            .ToList();

    /// <summary>
    /// Como <see cref="Resolver"/>, pero devuelve también los requisitos que un «No aplica» vigente deja sin ningún nivel (con
    /// <see cref="RequisitoEfectivo.Niveles"/> vacío y todos en <see cref="RequisitoEfectivo.NivelesNoAplica"/>). No se piden ni
    /// bloquean; el informe de cumplimiento los cuenta como al día (DECISION_LOG 2026-11-26, «Como cumplido»).
    /// </summary>
    public static IReadOnlyList<RequisitoEfectivo> ResolverConNoAplica(
        IEnumerable<RequisitoEnCapa> capas,
        Guid contratoAccesoId,
        IEnumerable<ExcepcionRequisito> excepciones,
        IEnumerable<EquivalenciaDocumental> equivalencias,
        EntidadRequisito entidad,
        Guid? sujetoId,
        TipoContratacion? tipoContratacion,
        DateOnly dia)
    {
        ArgumentNullException.ThrowIfNull(capas);
        ArgumentNullException.ThrowIfNull(excepciones);
        ArgumentNullException.ThrowIfNull(equivalencias);

        var candidatos = capas
            .Where(c => c.Requisito.Activo && c.Requisito.Entidad == entidad)
            .Where(c => entidad != EntidadRequisito.Trabajador || tipoContratacion is not { } tipo
                        || c.Requisito.TiposContratacion.Incluye(tipo))
            .ToList();
        if (candidatos.Count == 0)
            return [];

        var noAplican = excepciones
            .Where(e => e.ContratoAccesoId == contratoAccesoId && e.EstaVigente(dia)
                        && (e.SujetoId is null || e.SujetoId == sujetoId))
            .Select(e => e.RequisitoId)
            .ToHashSet();
        var equivalentesPorRequisito = equivalencias
            .Where(e => e.Activa)
            .ToLookup(e => e.RequisitoId, e => e.TipoDocumentoId);

        return candidatos
            .GroupBy(c => c.Requisito.TipoDocumentoId)
            .Select(grupo =>
            {
                var ordenados = grupo.OrderBy(c => c.Capa).ThenBy(c => c.Requisito.Id).ToList();
                var quitados = ordenados
                    .Where(c => c.Requisito.NivelOrigen != NivelExigencia.N1 && noAplican.Contains(c.Requisito.Id))
                    .ToList();
                var exigidos = ordenados
                    .Except(quitados)
                    .Select(c => new NivelExigido(
                        c.Requisito, c.Capa,
                        equivalentesPorRequisito[c.Requisito.Id].Append(c.Requisito.TipoDocumentoId).ToHashSet()))
                    .ToList();
                return new RequisitoEfectivo(entidad, grupo.Key, exigidos, quitados);
            })
            .OrderBy(r => r.TipoDocumentoId)
            .ToList();
    }
}
