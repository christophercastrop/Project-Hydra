using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Documentos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Documentos;

/// <summary>
/// La vigencia de un Documento con el plazo de un Centro de Trabajo (<see cref="TipoDocumentoCentro.PeriodicidadEspecialMeses"/>)
/// para el estado y el porcentaje de ese Centro (decisión de Chris, 2026-12-24). La fecha es siempre la de
/// <see cref="ReglaBloqueoDeAcceso.VencimientoEfectivo"/>, la misma del acceso y de los avisos (<see cref="VencimientosEnCentros"/>).
///
/// <para>
/// El plazo solo cuenta si el Centro incluye el Tipo y este no está archivado. Una renuncia y un Documento que no caduca no se
/// adelantan. La tolerancia no interviene: solo decide el acceso (<see cref="VigenciaEnCentro"/> la distingue al pintar).
/// </para>
/// </summary>
public static class VencimientoEnCentro
{
    /// <summary>Los plazos propios de esos Centros, por Tipo de Documento y Centro.</summary>
    public static async Task<IReadOnlyDictionary<(Guid TipoDocumentoId, Guid CentroId), int>> CargarPlazosAsync(
        ITiposDocumentoQueryContext tiposDocumentoContext, IReadOnlyCollection<Guid> centroIds, CancellationToken cancellationToken) =>
        (await (
            from fila in tiposDocumentoContext.TiposDocumentoCentros
            where fila.Incluido && fila.PeriodicidadEspecialMeses != null && centroIds.Contains(fila.CentroId)
            join tipo in tiposDocumentoContext.TiposDocumento on fila.TipoDocumentoId equals tipo.Id
            where !tipo.Archivado
            select new { fila.TipoDocumentoId, fila.CentroId, Meses = fila.PeriodicidadEspecialMeses!.Value })
            .ToListAsync(cancellationToken))
            .ToDictionary(f => (f.TipoDocumentoId, f.CentroId), f => f.Meses);

    /// <summary>
    /// Cuándo vence el Documento en un Centro; <c>null</c> si no vence o no se sabe. Sin plazo del Centro
    /// (<paramref name="plazoMeses"/> <c>null</c>) es la fecha del propio Documento.
    /// </summary>
    public static DateOnly? Fecha(
        EstadoVigenciaDocumento estadoVigencia, DateOnly? fechaVencimiento, DateOnly fechaEmision, bool esRenuncia, int? plazoMeses) =>
        ReglaBloqueoDeAcceso.VencimientoEfectivo(
            new DocumentoParaAcceso(VigenciaDocumento.Rehidratar(estadoVigencia, fechaVencimiento), fechaEmision),
            esRenuncia ? null : plazoMeses);

    /// <summary>
    /// El estado del Documento en un Centro. El plazo solo puede empeorarlo: la fecha de un Centro no confirma la vigencia, así que
    /// un Documento sin confirmar sigue sin confirmar hasta que vence allí. Si contara como al día, el porcentaje subiría.
    /// </summary>
    public static EstadoDocumento Estado(
        EstadoVigenciaDocumento estadoVigencia, DateOnly? fechaVencimiento, DateOnly fechaEmision, bool esRenuncia, int? plazoMeses,
        DateOnly hoy, int umbralAmbarDias, int umbralRojoDias)
    {
        var propio = CalculadoraEstadoDocumento.Calcular(estadoVigencia, fechaVencimiento, hoy, umbralAmbarDias, umbralRojoDias);
        if (Fecha(estadoVigencia, fechaVencimiento, fechaEmision, esRenuncia, plazoMeses) is not { } fecha || fecha == fechaVencimiento)
            return propio;

        var enElCentro = CalculadoraEstadoDocumento.Calcular(VigenciaDocumento.VenceEl(fecha), hoy, umbralAmbarDias, umbralRojoDias);
        return estadoVigencia == EstadoVigenciaDocumento.SinConfirmar && enElCentro != EstadoDocumento.Vencido ? propio : enElCentro;
    }
}
