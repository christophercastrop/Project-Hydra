using System.Collections.Immutable;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Trabajadores;

namespace CaeManager.Domain.Inbound.Requisitos;

/// <summary>
/// Atributos normalizados anteriores a una edición. El corte es el último número de alta ya asignado
/// en el Tenant TCE, no la fecha de inicio del contrato. Cero incluye las altas anteriores al versionado.
/// Varias ediciones seguidas sin altas tienen el mismo corte y conservan el orden en que se guardaron.
/// </summary>
public sealed record RevisionRequisito(
    Guid TenantId, Guid Id, Guid PlantillaId, Guid TipoDocumentoId, Guid? RequisitoBaseId,
    long HastaAltaInclusive, bool TambienExistentes,
    OrigenRequisito Origen, NivelExigencia NivelOrigen, string? BaseNormativa, string? ReferenciaNormativa,
    ModoVigenciaRequisito ModoVigencia, int? VigenciaMeses, int? ToleranciaDias, bool BloqueaAcceso, bool BloqueaPago,
    string? Criterio, int? MesesAtrasLiquidacionSombra, PerfilDocumentoOficial? PerfilLiquidacionSombra,
    DestinatarioRequisito SePideA, TiposContratacion TiposContratacion, ImmutableArray<string> Equivalencias,
    AmbitoDocumentoRequisito AmbitoDocumento)
{
    // Identifica la edición que empezó a regir para los contratos ya existentes.
    // Las ediciones posteriores que solo alcanzan a las altas nuevas no la sustituyen.
    public Guid? RevisionAplicadaId { get; init; }

    public static RevisionRequisito AntesDeEditar(RequisitoPlantilla requisito, long hastaAltaInclusive, bool tambienExistentes) =>
        new(requisito.TenantId, requisito.Id, requisito.PlantillaId, requisito.TipoDocumentoId, requisito.RequisitoBaseId,
            hastaAltaInclusive, tambienExistentes, requisito.Origen, requisito.NivelOrigen,
            requisito.BaseNormativa, requisito.ReferenciaNormativa, requisito.ModoVigencia, requisito.VigenciaMeses,
            requisito.ToleranciaDias, requisito.BloqueaAcceso, requisito.BloqueaPago, requisito.Criterio,
            requisito.MesesAtrasLiquidacionSombra, requisito.PerfilLiquidacionSombra, requisito.SePideA,
            requisito.TiposContratacion, [.. requisito.Equivalencias], requisito.AmbitoDocumento);
}

/// <summary>El historial no cambia el identificador al que apuntan excepciones, equivalencias y ajustes.</summary>
public sealed class HistorialRequisito
{
    public static HistorialRequisito Vacio { get; } = new([]);
    public ImmutableArray<RevisionRequisito> Revisiones { get; }

    public HistorialRequisito(IEnumerable<RevisionRequisito> revisiones)
    {
        Revisiones = [.. revisiones];
        long corte = 0;
        foreach (var anterior in Revisiones)
        {
            if (anterior.HastaAltaInclusive < corte || anterior.Equivalencias.IsDefault)
                throw new ArgumentException("Historial incompleto o fuera de orden.", nameof(revisiones));
            corte = anterior.HastaAltaInclusive;
        }
    }

    public RequisitoPlantilla ParaContrato(RequisitoPlantilla actual, long alta)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(alta);
        RevisionRequisito? elegida = null;
        // Retroceder únicamente por los cambios que excluyeron a este contrato. Una edición para todos
        // interrumpe el recorrido aunque otra anterior se hubiera aplicado solo a contratos nuevos.
        for (var i = Revisiones.Length - 1; i >= 0; --i)
        {
            var revision = Revisiones[i];
            if (revision.Id != actual.Id || revision.TenantId != actual.TenantId
                || revision.PlantillaId != actual.PlantillaId || revision.TipoDocumentoId != actual.TipoDocumentoId
                || revision.RequisitoBaseId != actual.RequisitoBaseId)
                throw new InvalidOperationException("La revisión no pertenece al requisito.");
            if (revision.TambienExistentes || alta > revision.HastaAltaInclusive)
                break;
            elegida = revision;
        }

        return elegida is null ? actual : actual.ConAtributosAnteriores(elegida);
    }
}
