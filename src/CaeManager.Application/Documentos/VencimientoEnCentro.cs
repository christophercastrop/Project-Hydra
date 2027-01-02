using CaeManager.Domain.Documentos;

namespace CaeManager.Application.Documentos;

/// <summary>
/// La vigencia de un Documento con el plazo de un Centro de Trabajo (<see cref="TipoDocumentoCentro.PeriodicidadEspecialMeses"/>)
/// para el estado y el porcentaje de ese Centro (decisión de Chris, 2026-12-24). La fecha es siempre la de
/// <see cref="ReglaBloqueoDeAcceso.VencimientoEfectivo"/>, la misma del acceso y de los avisos (<see cref="VencimientosEnCentros"/>).
///
/// <para>
/// El plazo solo cuenta si el Centro incluye el Tipo y este no está archivado. Una renuncia y un Documento que no caduca no se
/// adelantan. La tolerancia contextual no interviene: solo decide el acceso (<see cref="VigenciaEnCentro"/> la distingue al pintar).
/// </para>
/// </summary>
public static class VencimientoEnCentro
{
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
        DateOnly hoy, int umbralAmbarDias, int umbralRojoDias, int? toleranciaMensualDias = null)
    {
        var propio = CalculadoraEstadoDocumento.Calcular(estadoVigencia, fechaVencimiento, hoy, umbralAmbarDias, umbralRojoDias, toleranciaMensualDias);
        if (Fecha(estadoVigencia, fechaVencimiento, fechaEmision, esRenuncia, plazoMeses) is not { } fecha || fecha == fechaVencimiento)
            return propio;

        var enElCentro = CalculadoraEstadoDocumento.Calcular(VigenciaDocumento.VenceEl(fecha), hoy, umbralAmbarDias, umbralRojoDias, toleranciaMensualDias);
        return estadoVigencia == EstadoVigenciaDocumento.SinConfirmar && enElCentro != EstadoDocumento.Vencido ? propio : enElCentro;
    }

    /// <summary>
    /// Lo que se enseña del Documento en un Centro: su estado y la fecha que lo explica. Mientras sigue sin confirmar no se enseña la
    /// del Centro: diría cuándo vence de algo cuya vigencia nadie ha confirmado.
    /// </summary>
    public static (EstadoDocumento Estado, DateOnly? Fecha) Situacion(
        EstadoVigenciaDocumento estadoVigencia, DateOnly? fechaVencimiento, DateOnly fechaEmision, bool esRenuncia, int? plazoMeses,
        DateOnly hoy, int umbralAmbarDias, int umbralRojoDias, int? toleranciaMensualDias = null)
    {
        var estado = Estado(estadoVigencia, fechaVencimiento, fechaEmision, esRenuncia, plazoMeses, hoy, umbralAmbarDias, umbralRojoDias, toleranciaMensualDias);
        return (estado, FechaQueSeEnsena(estado, estadoVigencia, fechaVencimiento, fechaEmision, esRenuncia, plazoMeses));
    }

    /// <summary>La fecha de <see cref="Situacion"/> para quien ya tiene el estado calculado.</summary>
    public static DateOnly? FechaQueSeEnsena(
        EstadoDocumento estado, EstadoVigenciaDocumento estadoVigencia, DateOnly? fechaVencimiento, DateOnly fechaEmision, bool esRenuncia,
        int? plazoMeses) =>
        estado == EstadoDocumento.SinConfirmar ? fechaVencimiento : Fecha(estadoVigencia, fechaVencimiento, fechaEmision, esRenuncia, plazoMeses);

    /// <summary>El plazo que un Centro pone a un Tipo; <c>null</c> si no lo incluye, no le pone plazo o el Tipo está archivado.</summary>
    public static int? PlazoMeses(TipoDocumentoCentro? filaDelCentro, bool tipoArchivado) =>
        !tipoArchivado && filaDelCentro is { Incluido: true } ? filaDelCentro.PeriodicidadEspecialMeses : null;
}
