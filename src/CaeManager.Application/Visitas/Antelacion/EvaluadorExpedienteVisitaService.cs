using CaeManager.Domain.Common;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Documentos;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Visitas;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Visitas.Antelacion;

public interface IEvaluadorExpedienteVisitaService
{
    /// <summary>
    /// Sella el expediente completo de una Visita activa hasta su fecha de fin inclusive, según el día de negocio.
    /// Devuelve true solo si esta llamada guardó el sello. Lee la Visita sin recargarla (<c>ObtenerPorIdAsync</c>) y recibe
    /// la instancia rastreada con los cambios en memoria de quien la llama, y su guardado los incluye. La reapertura
    /// (<c>ReabrirExpedienteVisitaCommand</c>) depende de las dos cosas para ser atómica; no cambiar a
    /// <c>ObtenerPorIdActualizadoAsync</c>, que revertiría la reapertura antes de evaluarla.
    /// </summary>
    Task<bool> EvaluarAsync(Guid visitaId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Tras un cambio ajeno a la Visita, evalúa su estado vigente. Si se conservan copias rastreadas hay que
    /// recargar la Visita antes de evaluarla. Con una única copia basta la evaluación ordinaria.
    /// </summary>
    Task<bool> EvaluarActualizadaAsync(Guid visitaId, CancellationToken cancellationToken = default) =>
        EvaluarAsync(visitaId, cancellationToken);

    /// <summary>
    /// Reevalúa las visitas todavía sin sellar a las que afecta un Documento — las del
    /// trabajador si es documentación de trabajador, o las de los Trabajadores de esa Empresa
    /// si es documentación de empresa (la regla común mira la Empresa de cada participante). Es el disparador natural al crear o renovar un
    /// documento; los documentos de otros ámbitos (cliente, vehículo, proyecto) no
    /// intervienen en el expediente de una visita y se ignoran.
    /// </summary>
    Task EvaluarPorDocumentoAsync(Guid documentoId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Decide cuándo el expediente documental de una Visita pasa a estar completo y
/// congela ahí la matriz de antelación (<see cref="CalculadoraAntelacionVisita"/>).
///
/// "Completo" significa que <b>ningún participante de la Visita está bloqueado en su Centro</b>, con la misma regla
/// de bloqueo que el resto de superficies (D-4, decisión del 2026-11-15 sobre la #2005): solo cuentan los requisitos
/// que el Centro marca con <c>BloqueaAcceso</c>, con la vigencia propia y la tolerancia del Centro, y un documento
/// de Empresa ausente o que ya no vale bloquea a todos los participantes de esa Empresa
/// (<see cref="ReglaBloqueoDeAcceso"/>, <see cref="IEvaluacionDeAccesoDelTenant.EvaluarTrabajadoresEnCentroAsync"/>).
/// Hasta esa decisión el expediente tenía una regla propia —todo documento requerido, sin tolerancia y con los
/// documentos de la Empresa del Centro— que podía dar por incompleto a quien el Centro deja entrar, o al revés.
///
/// El sello es de un solo sentido: si después se añade un trabajador y vuelve a
/// faltar papel, no se retira (ver <see cref="Visita.MarcarExpedienteCompleto"/>).
/// La única vía que lo retira es la reapertura expresa del Gestor CAE con el Centro en su
/// Asignación de Cartera (D-4, decisión del 2026-11-15: <c>ReabrirExpedienteVisitaCommand</c>),
/// que vuelve a llamar a este evaluador al momento.
/// </summary>
public class EvaluadorExpedienteVisitaService(
    IVisitasQueryContext visitasContext,
    ICentrosQueryContext centrosContext,
    IDocumentosQueryContext documentosContext,
    ITrabajadoresQueryContext trabajadoresContext,
    IEvaluacionDeAccesoDelTenant evaluacionDeAcceso,
    IConfiguracionQueryContext configuracionContext,
    IVisitaRepository visitaRepository,
    IUnitOfWork unitOfWork,
    ILogger<EvaluadorExpedienteVisitaService> logger,
    TimeProvider? reloj = null)
    : IEvaluadorExpedienteVisitaService
{
    public async Task<bool> EvaluarAsync(Guid visitaId, CancellationToken cancellationToken = default)
    {
        var visita = await visitaRepository.ObtenerPorIdAsync(visitaId, cancellationToken);
        return await SellarSiProcedeAsync(visita, cancellationToken);
    }

    public async Task<bool> EvaluarActualizadaAsync(Guid visitaId, CancellationToken cancellationToken = default)
    {
        var visita = await visitaRepository.ObtenerPorIdActualizadoAsync(visitaId, cancellationToken);
        return await SellarSiProcedeAsync(visita, cancellationToken);
    }

    private async Task<bool> SellarSiProcedeAsync(Visita? visita, CancellationToken cancellationToken)
    {
        // Sin solicitud de origen no hay nada que medir (visita creada a mano), y con el
        // expediente ya sellado no hay nada que rehacer. Se sale antes de consultar nada.
        // Una edición posterior al último día de la Visita no puede atribuirle un sello de hoy.
        if (visita is null || !visita.EstaActiva(reloj is null ? DiaDeNegocio.Hoy() : DiaDeNegocio.Hoy(reloj))
            || visita.FechaHoraSolicitudUtc is null || visita.FechaHoraExpedienteCompletoUtc is not null)
            return false;

        var parametros = await configuracionContext.ParametrosSistema.SingleAsync(cancellationToken);

        if (!await ExpedienteCompletoAsync(visita, cancellationToken))
            return false;

        var ahora = (reloj ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        if (!visita.EstaActiva(DiaDeNegocio.De(ahora))) return false;
        var antelacion = CalculadoraAntelacionVisita.Calcular(
            visita.ObtenerFechaHoraEntrada(parametros.HoraInicioJornada),
            visita.FechaHoraSolicitudUtc.Value,
            ahora,
            parametros.HorasAvisoVisita,
            parametros.HorasCriticasVisita,
            parametros.HoraInicioJornada,
            parametros.HoraFinJornada);

        // Editar y reactivar ya guardaron y absorben el fallo del sello. Se conserva la
        // instancia rastreada (incluida una reapertura explícita) tal como llegó al sellado.
        using var instantanea = (unitOfWork as IRestauracionCambiosDeComando)?.CapturarRestauracion();
        try
        {
            if (!visita.MarcarExpedienteCompleto(ahora, antelacion)) return false;
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            instantanea?.Restaurar();
            throw;
        }

        logger.LogInformation(
            "Expediente de la visita {VisitaId} completo: antelación nominal {Nominal}h, efectiva {Efectiva}h, tramo {Tramo}, atribución {Atribucion}.",
            visita.Id, antelacion.NominalHoras, antelacion.EfectivaHoras, antelacion.Tramo, antelacion.Atribucion);

        return true;
    }

    internal static IQueryable<Visita> Pendientes(IVisitasQueryContext contexto)
    {
        var hoy = DiaDeNegocio.Hoy();
        return contexto.Visitas
            .Where(v => v.FechaHoraSolicitudUtc != null && v.FechaHoraExpedienteCompletoUtc == null && !v.EstaCancelada && v.FechaFin >= hoy);
    }

    public async Task EvaluarPorDocumentoAsync(Guid documentoId, CancellationToken cancellationToken = default)
    {
        var propietario = await documentosContext.Documentos
            .Where(d => d.Id == documentoId)
            .Select(d => new { d.TrabajadorId, d.EmpresaId })
            .FirstOrDefaultAsync(cancellationToken);

        if (propietario is null) return;

        var pendientes = Pendientes(visitasContext);

        List<Guid> visitaIds;

        if (propietario.TrabajadorId is { } trabajadorId)
        {
            visitaIds = await visitasContext.VisitasTrabajadores
                .Where(vt => vt.TrabajadorId == trabajadorId)
                .Join(pendientes, vt => vt.VisitaId, v => v.Id, (vt, v) => v.Id)
                .Distinct()
                .ToListAsync(cancellationToken);
        }
        else if (propietario.EmpresaId is { } empresaId)
        {
            // D-4: la regla común evalúa los documentos de la Empresa de cada participante (EmpresaId o, sin ella,
            // SubcontrataId), no los de la Empresa del Centro. Las Visitas afectadas son las de los Trabajadores de
            // esa Empresa, aunque el Centro sea de otra (una Subcontrata en el Centro de su contratista).
            var trabajadorIds = await trabajadoresContext.Trabajadores
                .Where(t => t.EmpresaId == empresaId || (t.EmpresaId == null && t.SubcontrataId == empresaId))
                .Select(t => t.Id)
                .ToListAsync(cancellationToken);

            visitaIds = await visitasContext.VisitasTrabajadores
                .Where(vt => trabajadorIds.Contains(vt.TrabajadorId))
                .Join(pendientes, vt => vt.VisitaId, v => v.Id, (vt, v) => v.Id)
                .Distinct()
                .ToListAsync(cancellationToken);
        }
        else
        {
            return;
        }

        await ReevaluarPendientesAsync(this, visitaIds, logger, cancellationToken);
    }

    internal static async Task ReevaluarPendientesAsync(IEvaluadorExpedienteVisitaService evaluador,
        IEnumerable<Guid> ids, ILogger? registro, CancellationToken cancellationToken)
    {
        foreach (var id in ids)
        {
            for (var intento = 0; intento < 2; intento++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await evaluador.EvaluarActualizadaAsync(id, cancellationToken);
                    break;
                }
                catch (DbUpdateConcurrencyException) when (intento == 0)
                {
                    // Una sola relectura por Visita. Otra sesión pudo cancelarla o sellarla ya.
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    registro?.LogWarning("No se pudo reevaluar la Visita {VisitaId}. {Diagnostico}", id, DiagnosticoExcepcion.Describir(ex));
                    break;
                }
            }
        }
    }

    private async Task<bool> ExpedienteCompletoAsync(Visita visita, CancellationToken cancellationToken)
    {
        var centro = await centrosContext.Centros
            .Where(c => c.Id == visita.CentroId)
            .Select(c => new { c.GestionCae })
            .FirstOrDefaultAsync(cancellationToken);

        if (centro is null) return false;

        var trabajadorIds = await visitasContext.VisitasTrabajadores
            .Where(vt => vt.VisitaId == visita.Id)
            .Select(vt => vt.TrabajadorId)
            .Distinct()
            .ToListAsync(cancellationToken);

        // Una visita sin trabajadores todavía no es un expediente que se pueda dar por
        // completo — es una visita a medio dar de alta.
        if (trabajadorIds.Count == 0) return false;

        // Un participante que ya no se resuelve (Trabajador eliminado) no se puede evaluar: la regla común lo
        // omitiría y el sello, que solo retira una reapertura expresa, quedaría puesto sin mirarlo. Sin todos evaluados, no se sella.
        var resueltos = await trabajadoresContext.Trabajadores
            .CountAsync(t => trabajadorIds.Contains(t.Id), cancellationToken);
        if (resueltos < trabajadorIds.Count) return false;

        // P1-X2: un Centro sin gestión CAE no exige documentos — el expediente no tiene nada que reunir y está
        // completo en cuanto sabe quién va. Va después de las dos comprobaciones anteriores (Codex r2, #2266): una
        // visita sin participantes, o con uno eliminado, sigue incompleta también aquí.
        if (centro.GestionCae == Domain.Centros.ModalidadGestionCae.SinGestionCae)
            return true;

        // D-4 (#2005, decisión del 2026-11-15): la misma regla de bloqueo que el resto de superficies, sin copia propia.
        // Completo = ningún requisito bloqueante del Centro (BloqueaAcceso, con su vigencia propia y su tolerancia)
        // bloquea a ningún participante, ni por un documento suyo ni por uno de su Empresa.
        var requisitos = await evaluacionDeAcceso.EvaluarTrabajadoresEnCentroAsync(visita.CentroId, trabajadorIds, cancellationToken);
        return !requisitos.Any(r => ReglaBloqueoDeAcceso.Bloquea(r.Resultado.Situacion));
    }
}
