using System.Diagnostics;
using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.DocumentosIa;
using CaeManager.Application.HerramientasPdf;
using CaeManager.Domain.Common;
using CaeManager.Domain.DocumentosIa;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Trabajadores.Extraccion;

/// <summary>
/// Servicio de extracción de Trabajadores que registra la aplicación: primero el parser
/// local (<see cref="IExtractorTrabajadoresLocal"/>) y, solo si el documento no cuadra, la IA
/// (<c>respaldoIa</c>, el cliente de Anthropic de siempre). El camino local no envía nada fuera
/// de la aplicación ni se paga; el de respaldo reserva antes la lectura (<see cref="IReservaLecturasIa"/>).
///
/// No cambia cuándo se dispara el flujo: el Nivel 0 (instrucción de tratamiento con IA del
/// Tenant propietario), la configuración por tipo de documento y el resto de condiciones las
/// sigue evaluando <c>DeteccionTrabajadoresService</c> antes de llamar aquí, su único consumidor
/// (por eso este fichero figura como exento en el ratchet del Nivel 0, como el adaptador del
/// router). Este servicio solo decide con qué se lee un documento al que ya se decidió leer.
///
/// Trazabilidad: el origen (<c>ParserLocal</c> o <c>Ia</c>) y, si cayó a la IA, el
/// <see cref="MotivoNoCuadra"/> salen en el log estructurado y en el contador
/// <see cref="Observabilidad.ExtraccionesTrabajadores"/>. Nunca nombres ni DNI. La lectura de
/// pago queda además en <see cref="AuditoriaExtraccionIa"/>, con su coste: cuenta en los topes y
/// en el gasto de IA del Tenant.
/// </summary>
public sealed class ExtraccionTrabajadoresConParserLocalService(
    IExtractorTrabajadoresLocal parserLocal,
    ILecturaDeTrabajadoresDePago respaldoIa,
    IReservaLecturasIa reservas,
    ILogger<ExtraccionTrabajadoresConParserLocalService> logger) : IExtraccionTrabajadoresIaService
{
    public const string OrigenParserLocal = "ParserLocal";
    public const string OrigenIa = "Ia";

    public async Task<Result<IReadOnlyList<TrabajadorExtraidoDto>>> ExtraerAsync(
        byte[] contenidoPdf, CancellationToken cancellationToken = default, Guid? documentoId = null)
    {
        ResultadoExtraccionLocal local;

        try
        {
            local = await parserLocal.ExtraerAsync(contenidoPdf, cancellationToken);
        }
        // No haber podido leerlo ahora no es un «no cuadra»: pagar la IA por eso no arregla nada, y el análisis se repite solo.
        catch (Exception ex) when (ex is not (OperationCanceledException or PresupuestoMemoriaAgotadoException or EntradaPdfRetenidaException))
        {
            // Un fallo del parser no puede dejar al documento sin lectura: es un «no cuadra» más.
            // Sin el mensaje de la excepción en el log: viene de un PDF de un tercero.
            logger.LogWarning(
                "El parser local de Trabajadores falló ({TipoExcepcion}); se usa la IA.", ex.GetType().Name);
            local = ResultadoExtraccionLocal.NoCuadra(MotivoNoCuadra.ErrorInterno);
        }

        if (local.Cuadra)
        {
            Registrar(OrigenParserLocal, motivo: null, local.Trabajadores.Count);
            return Result.Exito(local.Trabajadores);
        }

        var motivo = local.Motivo!.Value;
        if (motivo == MotivoNoCuadra.PaginasIncompletas)
        {
            Registrar(OrigenParserLocal, motivo, trabajadores: 0);
            return Result.Fallo<IReadOnlyList<TrabajadorExtraidoDto>>(ErroresLecturaPdf.DePaginasIncompletas());
        }

        var reserva = await reservas.ReservarAsync(
            Convert.ToHexStringLower(SHA256.HashData(contenidoPdf)), AuditoriaExtraccionIa.TipoListadoDePersonal, documentoId, cancellationToken);
        if (reserva.EsFallido)
            return Result.Fallo<IReadOnlyList<TrabajadorExtraidoDto>>(reserva.Error);

        var cronometro = Stopwatch.StartNew();
        var lectura = await respaldoIa.LeerAsync(contenidoPdf, cancellationToken);
        await CompletarAsync(reserva.Valor, lectura, cronometro.ElapsedMilliseconds);

        Registrar(OrigenIa, motivo, lectura.Resultado.EsFallido ? 0 : lectura.Resultado.Valor.Count);
        return lectura.Resultado;
    }

    /// <summary>
    /// Con una lectura ya pagada, no se cancela y su fallo no tira el resultado: repetir el análisis la pagaría otra vez. La
    /// reserva sin cerrar sigue contando para los topes; lo que falta es su coste.
    /// </summary>
    private async Task CompletarAsync(Guid auditoriaId, LecturaDeTrabajadoresDePago lectura, long tiempoMs)
    {
        var fallo = lectura.Resultado.EsFallido ? lectura.Resultado.Error : null;
        // El cero de una fallida dice que no se cobró: uno calculado (sin tokens declarados, tarifa a cero) no lo prueba.
        decimal? coste = fallo is null ? lectura.CosteEstimado
            : FallosIaSinCobro.Es(fallo) ? 0m
            : lectura.CosteEstimado is 0m ? null : lectura.CosteEstimado;
        var desenlace = new DesenlaceLecturaIa(
            fallo is null ? lectura.ProveedorCodigo : AuditoriaExtraccionIa.ProveedorNinguno, tiempoMs,
            CosteEstimadoOcr: null, CosteEstimado: coste,
            Incidencias: fallo?.Mensaje, ModeloExacto: lectura.ModeloExacto, RequestId: lectura.RequestId,
            ProveedoresInvocados: lectura.ProveedorCodigo);
        try
        {
            await reservas.CompletarAsync(auditoriaId, desenlace, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(
                "No se pudo cerrar la lectura con IA {AuditoriaId}: su coste no consta en el gasto. {Diagnostico}",
                auditoriaId, DiagnosticoExcepcion.Describir(ex));
        }
    }

    private void Registrar(string origen, MotivoNoCuadra? motivo, int trabajadores)
    {
        var etiquetaMotivo = motivo?.ToString() ?? "Cuadra";

        Observabilidad.ExtraccionesTrabajadores.Add(
            1,
            new KeyValuePair<string, object?>("origen", origen),
            new KeyValuePair<string, object?>("motivo", etiquetaMotivo));

        logger.LogInformation(
            "Extracción de Trabajadores resuelta por {Origen} ({Motivo}): {Trabajadores} Trabajadores.",
            origen, etiquetaMotivo, trabajadores);
    }
}
