using CaeManager.Application.Common;
using CaeManager.Application.Cumplimiento;
using CaeManager.Domain.Comunicaciones;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CaeManager.Application.Comunicaciones.LecturaVega;

/// <summary>
/// Lectura en segundo plano, por Vega, de los adjuntos de entrada de un Tenant (DN-K, D1 (a), 2026-11-22): los que han
/// llegado en un mensaje <see cref="DireccionMensaje.Entrante"/> (ingesta de correo y de WhatsApp), nunca los que se
/// envían. Guarda una <see cref="LecturaVegaAdjunto"/> por adjunto, con lo necesario para que la bandeja derive después
/// «CAE», «no CAE» o «dudoso» (D2, D3); no guarda candidatos por nombre.
///
/// <para>
/// Corre con el Tenant propietario del adjunto como Tenant ambiente (lo fija el hosted service con
/// <c>AmbitoTenantExplicito</c>); el filtro global y RLS hacen el resto. Las tres puertas se comprueban antes de
/// consultar nada, en este orden: <see cref="LecturaVegaAdjuntoOptions.Activa"/> (interruptor propio de este paso,
/// apagado por defecto), <see cref="ExtraccionDocumentoAdjuntoOptions.Activa"/> (compartida con F-05, apagada por
/// defecto) y Nivel 0 del Tenant. El hosted service ya mira las dos primeras, pero se repiten aquí para que un llamador
/// directo tampoco las salte. <see cref="LectorVegaAdjunto"/> vuelve a comprobar las dos últimas antes de abrir cada
/// archivo; la primera no, porque el lector es compartido con F-05 y F-05 no depende de ella.
/// </para>
///
/// <para>
/// Idempotente: solo lee adjuntos sin lectura guardada, y la unicidad (TenantId, AdjuntoMensajeId) de la tabla impide
/// una segunda fila aunque dos ejecuciones coincidan. Una lectura fallida se guarda como <c>Fallida</c> y no se
/// reintenta (tampoco ante un error pasajero del proveedor, que hoy no se distingue: hueco declarado en la PR 1 de
/// DN-K). Está desacoplado de la ingesta: un fallo aquí no la toca.
/// </para>
///
/// <para>
/// Solo lee los adjuntos ingeridos en <see cref="VentanaDeLectura"/> (por <see cref="AdjuntoMensaje.FechaIngestaUtc"/>)
/// y aún pendientes de reparto, y nunca usa la caché documental: cada lectura va al proveedor.
/// </para>
/// </summary>
public sealed class LecturaVegaAdjuntosEntrantesService(
    IComunicacionesQueryContext comunicacionesContext, LectorVegaAdjunto lector,
    ILecturaVegaAdjuntoRepository repositorio, IUnitOfWork unitOfWork,
    IOptions<LecturaVegaAdjuntoOptions> opcionesLectura, IOptions<ExtraccionDocumentoAdjuntoOptions> opciones,
    IInstruccionTratamientoIaService instruccionTratamientoIa, ITenantActual tenantActual,
    ILogger<LecturaVegaAdjuntosEntrantesService> logger)
{
    /// <summary>Adjuntos que se leen como mucho en una pasada por Tenant.</summary>
    public const int LoteMaximo = 20;

    /// <summary>
    /// Solo se leen los adjuntos ingeridos en este margen (hora de ingesta, no de envío). Encender la puerta no lanza una lectura del histórico: ese
    /// relleno, si se quiere, es una decisión aparte (coste de IA y tratamiento de datos antiguos).
    /// </summary>
    public static readonly TimeSpan VentanaDeLectura = TimeSpan.FromDays(1);

    internal const string TipoEsperadoSinPresuponer =
        "documento adjunto a un correo o mensaje entrante; puede ser documentación CAE o no serlo, infiere el tipo libremente del contenido";

    /// <summary>Motivo de una lectura fallida por una excepción, no por un error del router.</summary>
    public const string MotivoExcepcion = "LecturaVega.Excepcion";

    /// <summary>Lee los adjuntos de entrada pendientes del Tenant ambiente. Devuelve cuántas lecturas guardó.</summary>
    public async Task<int> LeerPendientesAsync(CancellationToken cancellationToken)
    {
        // Interruptor propio primero: con él apagado (por defecto) no cuenta lo que diga la puerta compartida con F-05.
        if (!opcionesLectura.Value.Activa)
            return 0;
        if (!opciones.Value.Activa)
            return 0;
        if (tenantActual.TenantId is not { } tenantId || !await instruccionTratamientoIa.EstaHabilitadaAsync(tenantId, cancellationToken))
            return 0;

        // La ventana se mide con la hora de ingesta, no con la de envío del mensaje (un correo enviado hace días y
        // recibido ahora se lee; uno ingerido antes de que existiera la columna, no). Solo los adjuntos aún por repartir:
        // uno ya asignado, rechazado, descartado o dividido lo ha resuelto una persona y leerlo solo costaría.
        var desde = DateTime.UtcNow - VentanaDeLectura;
        var pendientes = await (
                from adjunto in comunicacionesContext.AdjuntosMensaje
                join mensaje in comunicacionesContext.Mensajes on adjunto.MensajeId equals mensaje.Id
                where mensaje.Direccion == DireccionMensaje.Entrante
                      && adjunto.FechaIngestaUtc != null
                      && adjunto.FechaIngestaUtc >= desde
                      && adjunto.EstadoReparto == EstadoRepartoAdjunto.Pendiente
                      && !comunicacionesContext.LecturasVegaAdjunto.Any(l => l.AdjuntoMensajeId == adjunto.Id)
                orderby adjunto.FechaIngestaUtc
                select new { adjunto.Id, adjunto.ArchivoUrl, adjunto.NombreArchivo })
            .Take(LoteMaximo)
            .ToListAsync(cancellationToken);

        var guardadas = 0;
        foreach (var adjunto in pendientes)
        {
            cancellationToken.ThrowIfCancellationRequested();

            LecturaVegaAdjunto? lectura;
            try
            {
                // Sin caché documental: ni se sirve de una lectura anterior ni deja una para otros (DN-K).
                var resultado = await lector.LeerAsync(
                    adjunto.ArchivoUrl, adjunto.NombreArchivo, TipoEsperadoSinPresuponer, usarCache: false, cancellationToken);
                if (resultado.EsFallido)
                {
                    lectura = LecturaVegaAdjunto.Fallida(adjunto.Id, resultado.Error.Codigo, DateTime.UtcNow);
                }
                else if (resultado.Valor is not { } leida)
                {
                    // Una puerta se cerró entre la comprobación de arriba y esta lectura: se para sin escribir.
                    break;
                }
                else
                {
                    lectura = Construir(adjunto.Id, leida);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (PresupuestoMemoriaAgotadoException)
            {
                // Sin hueco en el presupuesto de memoria: el adjunto sigue pendiente para la próxima pasada.
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Vega no pudo leer el adjunto {AdjuntoId}; se guarda como lectura fallida.", adjunto.Id);
                lectura = LecturaVegaAdjunto.Fallida(adjunto.Id, MotivoExcepcion, DateTime.UtcNow);
            }

            repositorio.Agregar(lectura);
            await unitOfWork.SaveChangesAsync(cancellationToken);
            guardadas++;
        }

        return guardadas;
    }

    /// <summary>
    /// Solo un dueño único por DNI o CIF se guarda (D3); varias coincidencias dejan el dueño vacío y la lectura queda
    /// «dudosa» para quien la derive.
    /// </summary>
    private static LecturaVegaAdjunto Construir(Guid adjuntoId, LecturaVegaDto leida) =>
        LecturaVegaAdjunto.Leida(
            adjuntoId, leida.EsCae, leida.TipoDetectado, leida.TipoDocumentoId, Math.Clamp(leida.Confianza, 0, 100),
            leida.CoincidenciasTrabajador == 1 ? leida.TrabajadorId : null,
            leida.CoincidenciasEmpresa == 1 ? leida.EmpresaId : null,
            leida.Modelo, DateTime.UtcNow);
}
