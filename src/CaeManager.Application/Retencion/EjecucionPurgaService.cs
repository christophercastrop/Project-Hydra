using CaeManager.Application.Asignaciones;
using CaeManager.Application.Common;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Documentos;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Application.Visitas;
using CaeManager.Domain.Common;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Domain.Retencion;
using CaeManager.Domain.Trabajadores;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CaeManager.Application.Retencion;

/// <summary>
/// Ejecuta una purga <b>ya autorizada</b>: anonimiza lo que entraba en la
/// propuesta y borra los archivos correspondientes.
///
/// Es el único punto del sistema que destruye datos personales, y por eso no
/// decide nada por su cuenta. Comprueba dos cosas antes de tocar nada —que la
/// solicitud esté programada y que su fecha haya llegado— y ambas las impone
/// el propio agregado (<see cref="SolicitudPurga.Ejecutar"/>), no este
/// servicio: aunque alguien lo invocara por error, una propuesta sin autorizar
/// no se ejecuta. Además exige que la política de retención de hoy la admita
/// (<see cref="PoliticaPurgaVigente"/>).
///
/// Se usa la <see cref="SolicitudPurga.FechaCorte"/> guardada y no "hoy": el
/// tiempo transcurrido entre la autorización y la ejecución no añade registros a
/// lo autorizado. En Trabajadores se vuelve a seleccionar con esa fecha y los datos
/// de hoy: el conjunto puede variar si entretanto se registró una baja anterior al
/// corte o un reingreso, pero nadie se anonimiza sin cumplir la regla
/// (<see cref="CriterioPurgaTrabajadores"/>), y si son más que los que registró la propuesta no se
/// anonimiza a nadie (<see cref="MasTrabajadoresQueLosPropuestos"/>). En Documentos, desde que
/// el plazo va por Tenant propietario y por tipo (decisión del 2026-11-18, R4), ni
/// siquiera la fecha basta: la lista de <see cref="DocumentoPropuestoPurga"/> que guardó
/// la detección es el tope, nunca se amplía, y de ella se purga solo lo que hoy sigue
/// cumpliendo el plazo (<see cref="CriterioPurgaDocumentos"/>). Una solicitud de
/// Documentos sin lista no se ejecuta (<see cref="SinListaDePropuestos"/>).
///
/// Todo ocurre en una sola transacción (<see cref="ITransaccionDeComando"/>):
/// anonimizar a un Trabajador y enmascarar sus datos personales en el historial
/// de auditoría (<see cref="IEnmascaradoAuditoriaTrabajadorAnonimizado"/>) se
/// confirman juntos o no se confirma ninguno. Con reintentos, la transacción
/// entera puede repetirse: borrar de nuevo un archivo ya borrado no falla.
/// </summary>
public class EjecucionPurgaService(
    IAsignacionesQueryContext asignacionesContext, IDocumentosQueryContext documentosContext, ITrabajadoresQueryContext trabajadoresContext,
    IVisitasQueryContext visitasContext, IRetencionQueryContext retencionContext,
    IConfiguracionQueryContext configuracionContext, ITiposDocumentoQueryContext tiposDocumentoContext,
    ISolicitudPurgaRepository solicitudRepositorio,
    IExtraccionIaCacheRepository extraccionIaCacheRepositorio,
    IFileStorageService almacenamiento,
    ITenantActual tenantActual,
    IUnitOfWork unitOfWork,
    ITransaccionDeComando transaccion,
    IEnmascaradoAuditoriaTrabajadorAnonimizado enmascaradoAuditoria,
    IAlertaOperativa alertaOperativa,
    IOptions<RetencionDatosOptions> opciones,
    ILogger<EjecucionPurgaService> logger)
{
    /// <summary>Por qué no se ejecuta una solicitud de Documentos sin lista de propuestos.</summary>
    public const string SinListaDePropuestos =
        "Esta propuesta de Documentos es anterior al plazo de conservación por Tenant propietario y no guarda qué " +
        "Documentos se propusieron: no se ejecuta. Cancélala y vuelve a buscar datos purgables.";

    /// <summary>Por qué no se ejecuta una solicitud de Trabajadores cuando cumplen la regla más de los que registró.</summary>
    public const string MasTrabajadoresQueLosPropuestos =
        "Ahora cumplen el plazo más Trabajadores que los que registró esta propuesta: no se ejecuta. " +
        "Cancélala y vuelve a buscar datos purgables.";

    /// <summary>Devuelve cuántos registros se anonimizaron.</summary>
    public async Task<int> EjecutarAsync(Guid solicitudId, DateOnly hoy, CancellationToken cancellationToken = default)
    {
        // Fallo cerrado — mismo criterio que DeteccionPurgaService: sin
        // tenant resuelto no hay ámbito seguro en el que ignorar el filtro
        // de soft-delete más abajo.
        if (tenantActual.TenantId is not { } tenantId) return 0;

        (ResultadoAnonimizacion Resultado, TipoDatoPurgable Tipo)? ejecucion = null;
        await transaccion.EjecutarAsync(async ct =>
        {
            ejecucion = await EjecutarEnTransaccionAsync(tenantId, solicitudId, hoy, ct);
            return Result.Exito();
        }, cancellationToken);

        if (ejecucion is not { } hecho) return 0;

        // Después del commit: un reintento de la transacción no deja dos líneas, y un commit
        // fallido no deja una que diga que la purga se hizo.
        logger.LogWarning(
            "Purga ejecutada: {Suprimidos}/{Candidatos} registros de tipo {Tipo} anonimizados, {Fallidos} con incidencias (solicitud {SolicitudId}).",
            hecho.Resultado.Suprimidos, hecho.Resultado.Candidatos, hecho.Tipo, hecho.Resultado.Fallidos, solicitudId);

        return hecho.Resultado.Suprimidos;
    }

    private async Task<(ResultadoAnonimizacion Resultado, TipoDatoPurgable Tipo)?> EjecutarEnTransaccionAsync(
        Guid tenantId, Guid solicitudId, DateOnly hoy, CancellationToken cancellationToken)
    {
        var solicitud = await solicitudRepositorio.ObtenerPorIdAsync(solicitudId, cancellationToken);
        if (solicitud is null) return null;

        // La política pudo cambiar después de autorizar: se comprueba aquí, donde se destruye, y no solo en quien llama.
        if (PoliticaPurgaVigente.Impedimento(opciones.Value, solicitud, hoy) is { } impedimento)
            throw new InvalidOperationException(impedimento.Mensaje);

        // Falla cerrada: una solicitud de Documentos sin lista de propuestos es anterior al plazo por Tenant
        // propietario (R4) y no dice qué Documentos se autorizaron. No se ejecuta ni se cierra como ejecutada; se
        // cancela y se vuelve a detectar.
        if (solicitud.TipoDato == TipoDatoPurgable.Documentos
            && !await retencionContext.DocumentosPropuestosPurga
                .AnyAsync(p => p.SolicitudPurgaId == solicitud.Id && p.TenantId == tenantId, cancellationToken))
            throw new InvalidOperationException(SinListaDePropuestos);

        // La propuesta de Trabajadores guarda cuántos eran, no quiénes: con más de los registrados, alguno no estaba
        // en lo autorizado. Se comprueba antes de tocar nada y sobre la misma lista que se anonimiza después.
        IReadOnlyList<Trabajador> trabajadores = solicitud.TipoDato == TipoDatoPurgable.TrabajadoresDadosDeBaja
            ? await TrabajadoresPurgablesAsync(tenantId, solicitud.FechaCorte, cancellationToken)
            : [];
        if (trabajadores.Count > solicitud.RegistrosAfectados)
            throw new InvalidOperationException(MasTrabajadoresQueLosPropuestos);

        // Lanza si no está autorizada o si no ha llegado la fecha. Se deja
        // propagar a propósito: llegar aquí sin autorización es un error de
        // programación, no un caso de negocio que haya que tragar.
        solicitud.Ejecutar(hoy);

        var ahora = DateTime.UtcNow;

        var resultado = solicitud.TipoDato switch
        {
            TipoDatoPurgable.Documentos => await AnonimizarDocumentosAsync(tenantId, solicitud.Id, hoy, ahora, cancellationToken),
            TipoDatoPurgable.TrabajadoresDadosDeBaja => await AnonimizarTrabajadoresAsync(tenantId, trabajadores, ahora, cancellationToken),
            _ => new ResultadoAnonimizacion(0, 0, [], [])
        };

        foreach (var incidencia in resultado.Incidencias)
            solicitudRepositorio.AgregarIncidencia(incidencia);

        // Resultado durable de ESTA ejecución, aparte de Estado — ver
        // SolicitudPurga.RegistrarResultadoEjecucion. Persistido en el mismo
        // SaveChangesAsync que el cambio de estado y las anonimizaciones: no
        // hay ventana en la que uno se guarde sin el otro.
        solicitud.RegistrarResultadoEjecucion(resultado.Candidatos, resultado.Suprimidos, resultado.Fallidos);

        await unitOfWork.SaveChangesAsync(cancellationToken);

        // La anonimización ya bloqueó estos Trabajadores. El borrado por conjunto incluye los perfiles
        // que se confirmaron antes de que la purga obtuviera ese bloqueo.
        if (resultado.TrabajadoresAnonimizados.Count > 0)
            await solicitudRepositorio.BorrarPerfilesTrabajadorAsync(tenantId, resultado.TrabajadoresAnonimizados, cancellationToken);

        // Después del guardado y dentro de la misma transacción: la función solo
        // enmascara a un Trabajador que la base ya ve anonimizado, y así alcanza
        // también a la entrada de auditoría que acaba de dejar la anonimización.
        foreach (var trabajadorId in resultado.TrabajadoresAnonimizados)
            await enmascaradoAuditoria.EnmascararAsync(trabajadorId, cancellationToken);

        return (resultado, solicitud.TipoDato);
    }

    /// <summary>
    /// Cuántos candidatos había, cuántos se suprimieron, las incidencias de los que no
    /// y qué Trabajadores se anonimizaron (para borrar sus perfiles y enmascarar su historial de auditoría).
    /// </summary>
    private readonly record struct ResultadoAnonimizacion(
        int Candidatos, int Suprimidos, IReadOnlyList<IncidenciaPurga> Incidencias, IReadOnlyList<Guid> TrabajadoresAnonimizados)
    {
        public int Fallidos => Candidatos - Suprimidos;
    }

    private async Task<ResultadoAnonimizacion> AnonimizarDocumentosAsync(
        Guid tenantId, Guid solicitudId, DateOnly hoy, DateTime ahora, CancellationToken cancellationToken)
    {
        // R4: la lista que propuso la detección es el tope y nunca se amplía. Dentro de ella se purga solo lo que
        // HOY sigue cumpliendo el plazo (CriterioPurgaDocumentos con los plazos y las fechas actuales): si después de
        // detectar se corrigió una vigencia o se alargó un plazo, el Documento se conserva. El desvío va siempre
        // hacia conservar. Todo en SQL.
        // IgnoreQueryFilters() + Where(TenantId) explícito — ver el comentario
        // equivalente en DeteccionPurgaService (P0-1/P0-3 de
        // Project-Hydra-Negocio/MATURITY_REVIEW.md): sin esto, un Documento
        // soft-deleted que SÍ hubiera entrado en la SolicitudPurga (porque la
        // detección ya lo ve, tras el fix de arriba) seguiría sin
        // anonimizarse aquí, dejando la purga incompleta a medio camino.
        var aniosTenant = await CriterioPurgaDocumentos.PlazoDelTenantAsync(
            configuracionContext.ParametrosSistema, tenantId, cancellationToken);
        var propuestos = documentosContext.Documentos
            .IgnoreQueryFilters()
            .Where(d => d.TenantId == tenantId)
            .Where(d => d.AnonimizadoEnUtc == null)
            .Where(d => retencionContext.DocumentosPropuestosPurga
                .Any(p => p.SolicitudPurgaId == solicitudId && p.TenantId == tenantId && p.DocumentoId == d.Id));
        var documentos = await CriterioPurgaDocumentos.Purgables(
                propuestos, tiposDocumentoContext.TiposDocumento.Where(t => t.TenantId == tenantId),
                trabajadoresContext.Trabajadores.IgnoreQueryFilters().Where(t => t.TenantId == tenantId),
                asignacionesContext.Asignaciones.Where(a => a.TenantId == tenantId),
                retencionContext.FinesDeVisita.Where(f => f.TenantId == tenantId), aniosTenant, hoy)
            .ToListAsync(cancellationToken);

        // El orden importa y antes estaba al revés. Anonimizar primero borra
        // ArchivoUrl de la fila; si el borrado del fichero fallaba después, la
        // purga seguía adelante y confirmaba: el documento quedaba marcado como
        // anonimizado, el PDF seguía en almacenamiento y la única referencia
        // que permitía encontrarlo ya no existía. Es decir, un reconocimiento
        // médico conservado para siempre y declarado suprimido — conformidad
        // falsa, y además irreparable, porque ningún reintento sabría ya qué
        // borrar.
        //
        // Ahora se borra el fichero ANTES de soltar su referencia y solo se
        // anonimiza si el borrado salió bien. Un fallo deja el documento
        // intacto, con su ArchivoUrl, de modo que sigue siendo localizable y
        // una purga posterior puede volver a intentarlo.
        var anonimizados = 0;
        var idsAnonimizados = new List<Guid>();
        var noSuprimidos = new List<Guid>();
        var incidencias = new List<IncidenciaPurga>();

        foreach (var documento in documentos)
        {
            if (documento.ArchivoUrl is { } archivo)
            {
                try
                {
                    await almacenamiento.EliminarAsync(archivo, cancellationToken);
                }
                catch (Exception ex)
                {
                    // No se aborta la purga entera por un archivo: el resto de
                    // la supresión sigue siendo válida y necesaria. Este
                    // documento se queda como estaba. El log conserva el
                    // diagnóstico depurado y la IncidenciaPurga durable
                    // conserva un motivo fijo.
                    logger.LogError(
                        "No se pudo borrar el archivo del documento {DocumentoId} durante la purga: se deja sin anonimizar para que un reintento posterior pueda encontrarlo. {Diagnostico}",
                        documento.Id, DiagnosticoExcepcion.Describir(ex));
                    noSuprimidos.Add(documento.Id);
                    incidencias.Add(IncidenciaPurga.Crear(
                        solicitudId, documento.Id, TipoIncidenciaPurga.FalloEliminacionArchivo,
                        "No se pudo eliminar el archivo del almacenamiento durante la purga."));
                    continue;
                }
            }

            documento.Anonimizar(ahora);
            anonimizados++;
            idsAnonimizados.Add(documento.Id);
        }

        // REC-036/DEC-34: la caché de extracción IA entra en el ciclo de vida
        // del Documento aquí, no en el borrado lógico reversible — ver el
        // comentario de ExtraccionIaCacheDocumento. Solo los Documentos que
        // de verdad se anonimizaron (idsAnonimizados, no "documentos": un
        // fallo de borrado de archivo deja el Documento intacto y su caché
        // no debe tocarse).
        if (idsAnonimizados.Count > 0)
            await extraccionIaCacheRepositorio.PurgarVinculadosADocumentosAsync(idsAnonimizados, cancellationToken);

        if (noSuprimidos.Count > 0)
        {
            // La solicitud ya se marcó ejecutada arriba (SolicitudPurga.Ejecutar):
            // nada va a reintentar esto automáticamente todavía. La alerta
            // sigue siendo el aviso inmediato, pero ya no es el único rastro
            // — cada documento sin suprimir queda también en IncidenciaPurga,
            // correlacionado con esta solicitud (SolicitudPurga.ResultadoEjecucion
            // = ConIncidencias), para que un futuro outbox de reintentos no
            // tenga que reinventar qué falló. El reintento automático en sí
            // sigue siendo la decisión de arquitectura pendiente, compartida
            // con el Módulo 7 (ver el informe del Módulo 2).
            alertaOperativa.Emitir(
                $"Purga {solicitudId}: {noSuprimidos.Count} documento(s) no se pudieron suprimir y quedan sin anonimizar. " +
                $"Ids: {string.Join(", ", noSuprimidos)}.",
                NivelAlertaOperativa.Critica);
        }

        return new ResultadoAnonimizacion(documentos.Count, anonimizados, incidencias, []);
    }

    private Task<List<Trabajador>> TrabajadoresPurgablesAsync(
        Guid tenantId, DateOnly fechaCorte, CancellationToken cancellationToken)
    {
        // La misma regla que la detección (CriterioPurgaTrabajadores), con la fecha de corte de la propuesta y los datos
        // de hoy. IgnoreQueryFilters() + Where(TenantId) explícito — ver el comentario de AnonimizarDocumentosAsync.
        var candidatos = trabajadoresContext.Trabajadores
            .IgnoreQueryFilters()
            .Where(t => t.TenantId == tenantId);
        return CriterioPurgaTrabajadores
            .Purgables(
                candidatos, asignacionesContext.Asignaciones.Where(a => a.TenantId == tenantId),
                retencionContext.FinesDeVisita.Where(f => f.TenantId == tenantId), fechaCorte)
            .ToListAsync(cancellationToken);
    }

    private async Task<ResultadoAnonimizacion> AnonimizarTrabajadoresAsync(
        Guid tenantId, IReadOnlyList<Trabajador> trabajadores, DateTime ahora, CancellationToken cancellationToken)
    {
        foreach (var trabajador in trabajadores)
            trabajador.Anonimizar(ahora);

        // La foto del Trabajador en sus asignaciones a Visitas (histórico congelado de la exportación de extranjeros del
        // mes) copia su documento y su nombre: se suprimen con él. La marca de extranjero cobrable se conserva.
        var idsTrabajadores = trabajadores.Select(t => t.Id).ToList();
        var fotos = idsTrabajadores.Count == 0
            ? []
            : await visitasContext.VisitasTrabajadores
                .Where(vt => vt.TenantId == tenantId && idsTrabajadores.Contains(vt.TrabajadorId))
                .ToListAsync(cancellationToken);
        foreach (var foto in fotos)
            foto.AnonimizarFoto();

        // Sin paso de almacenamiento externo — anonimizar un Trabajador no
        // puede fallar a medias hoy, así que no hay incidencias que registrar.
        return new ResultadoAnonimizacion(trabajadores.Count, trabajadores.Count, [], idsTrabajadores);
    }
}
