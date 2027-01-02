using CaeManager.Domain.Documentos;

namespace CaeManager.Application.Empresas.Queries.ObtenerVigenciaEmpresa;

/// <summary>
/// La celda de la matriz «Vigencia» vista desde un alcance de Centros (todos los del Trabajador, o el que elige el filtro de
/// Centro). Es una regla de lectura sin I/O, para que la pantalla y los tests compartan la misma:
/// <list type="bullet">
/// <item>Exigida en el alcance = algún Centro del alcance que lo exige a este Trabajador.</item>
/// <item>Sin documento: <see cref="EstadoCeldaVigencia.Falta"/> si se exige, <see cref="EstadoCeldaVigencia.NoAplica"/> si no.</item>
/// <item>Con documento que ningún Centro del alcance exige: opcional (<see cref="Exigida"/> falso), con su propia fecha.</item>
/// <item>Con la vigencia sin confirmar: <see cref="EstadoCeldaVigencia.SinConfirmar"/>.</item>
/// <item>En otro caso, el vencimiento efectivo de <see cref="ReglaBloqueoDeAcceso.VencimientoEfectivo"/> (la misma regla que decide el
/// acceso, para que la vista y el bloqueo no diverjan): si el Centro define una periodicidad especial, la fecha que llegue antes entre
/// la del documento y emisión + esos meses; si no, vale la del documento; «no caduca» nunca vence. Con varios Centros en el alcance manda
/// el vencimiento más temprano. Los tipos mensuales solo avisan tras vencer, durante el plazo de Parámetros del sistema.</item>
/// </list>
/// </summary>
public static class VigenciaEnAlcance
{
    public readonly record struct Resultado(EstadoCeldaVigencia Estado, DateOnly? Fecha, bool Exigida);

    /// <param name="alcance">Los Centros que se miran; <c>null</c> = todos los del Trabajador.</param>
    public static Resultado Resolver(
        VigenciaColumnaDto columna, VigenciaCeldaDto celda, IReadOnlyCollection<Guid>? alcance, DateOnly hoy, int umbralPorVencerDias)
    {
        var exigidaPor = alcance is null
            ? celda.ExigidaPorCentroIds
            : [.. celda.ExigidaPorCentroIds.Where(alcance.Contains)];
        var exigida = exigidaPor.Count > 0;

        if (celda.DocumentoId is null)
            return new(exigida ? EstadoCeldaVigencia.Falta : EstadoCeldaVigencia.NoAplica, null, exigida);

        if (!exigida)
            return new(EstadoCeldaVigencia.Vigente, celda.FechaVencimiento, false);

        // El vencimiento de cada Centro del alcance con SU regla (la fecha del documento, que la periodicidad del Centro puede adelantar).
        var vigenciaDelDocumento = celda.Estado == EstadoCeldaVigencia.SinConfirmar ? VigenciaDocumento.SinConfirmar
            : celda.FechaVencimiento is { } f ? VigenciaDocumento.VenceEl(f)
            : VigenciaDocumento.NoCaduca;
        var emision = celda.FechaEmision ?? hoy;
        var vencimientos = columna.ExigidoPor
            .Where(e => exigidaPor.Contains(e.CentroId))
            .Select(e => ReglaBloqueoDeAcceso.VencimientoEfectivo(new DocumentoParaAcceso(vigenciaDelDocumento, emision), e.PeriodicidadEspecialMeses))
            .OfType<DateOnly>()
            .ToList();

        // Ningún Centro le pone fecha: sin confirmar sigue sin confirmar; confirmado que no caduca, vigente.
        if (vencimientos.Count == 0)
            return vigenciaDelDocumento.Estado == EstadoVigenciaDocumento.SinConfirmar
                ? new(EstadoCeldaVigencia.SinConfirmar, null, true)
                : new(EstadoCeldaVigencia.Vigente, null, true);

        var fecha = vencimientos.Min();
        if (columna.ToleranciaMensualDias is { } plazo)
        {
            var mensual = CalculadoraEstadoDocumento.Calcular(VigenciaDocumento.VenceEl(fecha), hoy, umbralPorVencerDias, 0, plazo);
            if (vigenciaDelDocumento.Estado == EstadoVigenciaDocumento.SinConfirmar && mensual != EstadoDocumento.Vencido)
                return new(EstadoCeldaVigencia.SinConfirmar, null, true);
            return new(mensual switch
            {
                EstadoDocumento.Vencido => EstadoCeldaVigencia.Vencido,
                EstadoDocumento.EnToleranciaMensual => EstadoCeldaVigencia.EnToleranciaMensual,
                _ => EstadoCeldaVigencia.Vigente
            }, fecha, true);
        }

        var dias = fecha.DayNumber - hoy.DayNumber;
        var estado = dias < 0 ? EstadoCeldaVigencia.Vencido
            : dias <= umbralPorVencerDias ? EstadoCeldaVigencia.PorVencer
            : EstadoCeldaVigencia.Vigente;
        return new(estado, fecha, true);
    }
}
