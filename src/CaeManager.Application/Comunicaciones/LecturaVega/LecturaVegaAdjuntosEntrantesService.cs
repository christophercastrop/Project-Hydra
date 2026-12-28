using CaeManager.Application.Common;
using CaeManager.Application.Cumplimiento;
using CaeManager.Application.DocumentosIa;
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
/// apagado por defecto, y con él su tope diario, que falla cerrado), <see cref="ExtraccionDocumentoAdjuntoOptions.Activa"/>
/// (compartida con F-05, apagada por defecto) y Nivel 0 del Tenant. El hosted service ya mira las dos primeras, pero se repiten aquí para que un llamador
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
/// y aún pendientes de reparto, que no son una imagen en línea (<see cref="AdjuntoMensaje.IsInline"/>). Los adjuntos que
/// superan la comprobación local previa se envían al proveedor sin usar la caché documental.
/// </para>
///
/// <para>
/// Tope de coste (decisión de la coordinadora, 2026-11-22): como mucho
/// <see cref="LecturaVegaAdjuntoOptions.TopeDiarioPorTenant"/> lecturas guardadas por Tenant propietario y día UTC,
/// contando las leídas y las fallidas por su <see cref="LecturaVegaAdjunto.LeidaEnUtc"/>. Falla cerrado: sin tope válido
/// no se lee nada. El lote se recorta a lo que queda de tope antes de llamar a Vega, y al alcanzarlo se avisa con un
/// <c>LogWarning</c> una vez por Tenant y día (<see cref="AvisosTopeLecturaVegaAdjunto"/>).
/// </para>
/// </summary>
public sealed class LecturaVegaAdjuntosEntrantesService(
    IComunicacionesQueryContext comunicacionesContext, LectorVegaAdjunto lector,
    ILecturaVegaAdjuntoRepository repositorio,
    IOptions<LecturaVegaAdjuntoOptions> opcionesLectura, IOptions<ExtraccionDocumentoAdjuntoOptions> opciones,
    IInstruccionTratamientoIaService instruccionTratamientoIa, ITenantActual tenantActual,
    TimeProvider reloj, AvisosTopeLecturaVegaAdjunto avisosTope,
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
        // Falla cerrado: encender el interruptor sin fijar la cifra del tope no lee nada.
        if (opcionesLectura.Value.TopeDiarioValido is not { } tope)
            return 0;
        if (!opciones.Value.Activa)
            return 0;
        if (tenantActual.TenantId is not { } tenantId || !await instruccionTratamientoIa.EstaHabilitadaAsync(tenantId, cancellationToken))
            return 0;

        // Lecturas guardadas del día UTC en curso del Tenant ambiente (filtro global y RLS), leídas o fallidas.
        // Las que no llegaron a Vega porque el archivo agotó sus lecturas no gastan el tope.
        // Sin cota superior a propósito: una fila con la hora adelantada de otra réplica cuenta, no se escapa del tope.
        var ahora = reloj.GetUtcNow().UtcDateTime;
        var inicioDelDia = ahora.Date;
        var dia = DateOnly.FromDateTime(inicioDelDia);
        var hechasHoy = await comunicacionesContext.LecturasVegaAdjunto
            .CountAsync(l => l.LeidaEnUtc >= inicioDelDia && l.MotivoFallo != LimitesLecturasIa.CodigoDocumento, cancellationToken);
        // Segunda cota: los intentos de lectura de hoy en esta réplica, guardaran fila o no (un guardado que falla siempre
        // no deja fila y el adjunto se volvería a leer cada minuto).
        var cupo = Math.Max(tope - Math.Max(hechasHoy, avisosTope.LlamadasDe(tenantId, dia)), 0);

        // La ventana se mide con la hora de ingesta, no con la de envío del mensaje (un correo enviado hace días y
        // recibido ahora se lee; uno ingerido antes de que existiera la columna, no). Solo los adjuntos aún por repartir:
        // uno ya asignado, rechazado, descartado o dividido lo ha resuelto una persona y leerlo solo costaría.
        // Por debajo del lote se pide uno más de los que caben en el tope: si llega, el tope deja adjuntos sin leer.
        var desde = ahora - VentanaDeLectura;
        // Sin «cupo + 1» cuando el cupo ya llena el lote: con un tope de int.MaxValue desbordaría a negativo.
        var aPedir = cupo >= LoteMaximo ? LoteMaximo : cupo + 1;
        var candidatos = await (
                from adjunto in comunicacionesContext.AdjuntosMensaje
                join mensaje in comunicacionesContext.Mensajes on adjunto.MensajeId equals mensaje.Id
                where mensaje.Direccion == DireccionMensaje.Entrante
                      && adjunto.FechaIngestaUtc != null
                      && adjunto.FechaIngestaUtc >= desde
                      && adjunto.EstadoReparto == EstadoRepartoAdjunto.Pendiente
                      // Solo la lee el reparto, que no muestra las imágenes en línea: un DNI pegado lo lee Vega a demanda
                      // desde el adjunto del mensaje (DetectarActualizacionDocumentoDesdeAdjunto), no aquí.
                      && !adjunto.IsInline
                      && !comunicacionesContext.LecturasVegaAdjunto.Any(l => l.AdjuntoMensajeId == adjunto.Id)
                orderby adjunto.FechaIngestaUtc
                select new { adjunto.Id, adjunto.ArchivoUrl, adjunto.NombreArchivo })
            .Take(aPedir)
            .ToListAsync(cancellationToken);

        var pendientes = candidatos.Take(cupo).ToList();
        var guardadas = 0;
        var gastadas = 0;
        foreach (var adjunto in pendientes)
        {
            cancellationToken.ThrowIfCancellationRequested();

            LecturaVegaAdjunto? lectura;
            try
            {
                // Sin caché documental: ni se sirve de una lectura anterior ni deja una para otros (DN-K).
                var resultado = await lector.LeerAsync(
                    adjunto.ArchivoUrl, adjunto.NombreArchivo, TipoEsperadoSinPresuponer, usarCache: false, cancellationToken);
                // El Tenant agotó sus lecturas de pago: no se llamó a Vega y el adjunto sigue pendiente para otra pasada.
                if (resultado.EsFallido && resultado.Error.Codigo == LimitesLecturasIa.CodigoTenant)
                    break;

                if (resultado.EsFallido)
                {
                    // El mismo archivo ya se leyó cuatro veces en 24 horas (llegó en varios correos): tampoco se llamó, pero se
                    // guarda como fallida. Pendiente, volvería cada minuto por delante de los demás; así lo resuelve una persona.
                    if (resultado.Error.Codigo != LimitesLecturasIa.CodigoDocumento)
                        ContarLlamada();
                    lectura = LecturaVegaAdjunto.Fallida(adjunto.Id, resultado.Error.Codigo, reloj.GetUtcNow().UtcDateTime);
                }
                else if (resultado.Valor is not { } leida)
                {
                    // Una puerta se cerró entre la comprobación de arriba y esta lectura: se para sin escribir.
                    break;
                }
                else
                {
                    ContarLlamada();
                    lectura = Construir(adjunto.Id, leida);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // La llamada pudo llegar a Vega: cuenta para el tope aunque no deje fila.
                ContarLlamada();
                throw;
            }
            catch (ProcesoPdfInterrumpidoException ex)
            {
                // Pendiente volvería cada minuto por delante de los demás, y no hay intentos que contar: lo resuelve una persona.
                // Cuenta para el tope solo si llegó a leer alguna página.
                if (ex.ConLecturaPagada)
                    ContarLlamada();
                lectura = LecturaVegaAdjunto.Fallida(adjunto.Id, MotivoExcepcion, reloj.GetUtcNow().UtcDateTime);
            }
            catch (PresupuestoMemoriaAgotadoException)
            {
                // Sin hueco en el presupuesto de memoria: el adjunto sigue pendiente para la próxima pasada. No llegó a
                // Vega, así que no cuenta para el tope.
                break;
            }
            catch (Exception ex)
            {
                ContarLlamada();
                logger.LogWarning(
                    "Vega no pudo leer el adjunto {AdjuntoId}; se guarda como lectura fallida. {Diagnostico}",
                    adjunto.Id, DiagnosticoExcepcion.Describir(ex));
                lectura = LecturaVegaAdjunto.Fallida(adjunto.Id, MotivoExcepcion, reloj.GetUtcNow().UtcDateTime);
            }

            // Cada lectura se guarda sola (BAJA 5.1 de la revisión de la PR #2423): si otra réplica guardó antes la del
            // mismo adjunto, en una conmutación de líder, esta se descarta y el lote sigue con el adjunto siguiente.
            // Sin el token de parada: la lectura ya está pagada, y perderla por un apagado haría releer el adjunto.
            if (!await repositorio.GuardarSiNoExisteAsync(lectura, CancellationToken.None))
            {
                logger.LogInformation(
                    "El adjunto {AdjuntoId} ya tenía una lectura de Vega guardada por otra ejecución; se descarta esta.", adjunto.Id);
                continue;
            }

            guardadas++;
        }

        // Si la pasada no gastó todo el cupo, lo que queda por leer no espera por este tope.
        if (candidatos.Count > cupo && gastadas == cupo && avisosTope.PrimeraVez(tenantId, dia))
        {
            logger.LogWarning(
                "La lectura por Vega en segundo plano del tenant {TenantId} alcanzó su tope diario de {TopeDiario} lecturas el {DiaUtc}; los adjuntos pendientes se leerán en días siguientes (UTC) mientras sigan en la ventana de 24 horas desde su ingesta, y los que salgan de ella no se leen.",
                tenantId, tope, dia);
        }

        return guardadas;

        void ContarLlamada()
        {
            gastadas++;
            avisosTope.RegistrarLlamada(tenantId, dia);
        }
    }

    /// <summary>
    /// Solo un dueño único por DNI o CIF se guarda (D3); varias coincidencias dejan el dueño vacío y la lectura queda
    /// «dudosa» para quien la derive.
    /// </summary>
    private LecturaVegaAdjunto Construir(Guid adjuntoId, LecturaVegaDto leida) =>
        LecturaVegaAdjunto.Leida(
            adjuntoId, leida.EsCae, leida.TipoDetectado, leida.TipoDocumentoId, Math.Clamp(leida.Confianza, 0, 100),
            leida.CoincidenciasTrabajador == 1 ? leida.TrabajadorId : null,
            leida.CoincidenciasEmpresa == 1 ? leida.EmpresaId : null,
            leida.Modelo, reloj.GetUtcNow().UtcDateTime);
}
