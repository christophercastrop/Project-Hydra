using CaeManager.Application.Asignaciones;
using CaeManager.Application.Common;
using CaeManager.Application.Common.Archivos;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Documentos;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Application.Visitas;
using CaeManager.Domain.Archivos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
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
/// lo autorizado. En Trabajadores se aplica la regla con esa fecha y los datos
/// de hoy (<see cref="CriterioPurgaTrabajadores"/>), y si la cumplen más de los que registró la propuesta no se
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
/// confirman juntos o no se confirma ninguno.
///
/// Los archivos de los Documentos se borran después, con la purga ya confirmada (<see cref="BorrarArchivosAsync"/>). Si la
/// confirmación falla o no se sabe si llegó, no se borra ninguno.
/// </summary>
public class EjecucionPurgaService(
    IAsignacionesQueryContext asignacionesContext, IDocumentosQueryContext documentosContext, ITrabajadoresQueryContext trabajadoresContext,
    IVisitasQueryContext visitasContext, IRetencionQueryContext retencionContext,
    IConfiguracionQueryContext configuracionContext, ITiposDocumentoQueryContext tiposDocumentoContext,
    ISolicitudPurgaRepository solicitudRepositorio,
    IExtraccionIaCacheRepository extraccionIaCacheRepositorio,
    IFileStorageService almacenamiento,
    IRegistroArchivosPendientes registroArchivos,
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
        await transaccion.EjecutarConRecuperacionAsync(async ct =>
        {
            ejecucion = await EjecutarEnTransaccionAsync(tenantId, solicitudId, hoy, ct);
            return Result.Exito();
        }, cancellationToken);

        if (ejecucion is not { } hecho) return 0;

        // Después del commit: un reintento de la transacción no deja dos líneas, y un commit
        // fallido no deja una que diga que la purga se hizo.
        var suprimidos = hecho.Resultado.Archivos.Count > 0
            ? await BorrarArchivosAsync(tenantId, solicitudId, hecho.Resultado)
            : hecho.Resultado.Candidatos;
        logger.LogWarning(
            "Purga ejecutada: {Suprimidos}/{Candidatos} registros de tipo {Tipo} suprimidos, {Fallidos} con incidencias (solicitud {SolicitudId}).",
            suprimidos, hecho.Resultado.Candidatos, hecho.Tipo, hecho.Resultado.Candidatos - suprimidos, solicitudId);

        return suprimidos;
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

        // Si hoy cumplen la regla más Trabajadores de los que registró la propuesta, no se ejecuta. Se comprueba antes de
        // tocar nada y sobre la misma lista que se anonimiza después.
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
            _ => new ResultadoAnonimizacion(0, [], [])
        };

        // Resultado durable de ESTA ejecución, aparte de Estado — ver SolicitudPurga.RegistrarResultadoEjecucion. Con
        // archivos por borrar todavía no se conoce: lo registra BorrarArchivosAsync.
        if (resultado.Archivos.Count == 0)
            solicitud.RegistrarResultadoEjecucion(resultado.Candidatos, resultado.Candidatos, 0);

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
    /// Cuántos registros se anonimizaron, los archivos que quedan por borrar
    /// y qué Trabajadores se anonimizaron (para borrar sus perfiles y enmascarar su historial de auditoría).
    /// </summary>
    private readonly record struct ResultadoAnonimizacion(
        int Candidatos, IReadOnlyList<ArchivoPorBorrar> Archivos, IReadOnlyList<Guid> TrabajadoresAnonimizados);

    private readonly record struct ArchivoPorBorrar(Guid DocumentoId, string Clave);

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
        var propuestos = DocumentosConPapelera(tenantId)
            .Where(d => d.AnonimizadoEnUtc == null)
            .Where(d => retencionContext.DocumentosPropuestosPurga
                .Any(p => p.SolicitudPurgaId == solicitudId && p.TenantId == tenantId && p.DocumentoId == d.Id));
        var documentos = await CriterioPurgaDocumentos.Purgables(
                propuestos, tiposDocumentoContext.TiposDocumento.Where(t => t.TenantId == tenantId),
                trabajadoresContext.Trabajadores.IgnoreQueryFilters().Where(t => t.TenantId == tenantId),
                asignacionesContext.Asignaciones.Where(a => a.TenantId == tenantId),
                retencionContext.FinesDeVisita.Where(f => f.TenantId == tenantId), aniosTenant, hoy)
            .ToListAsync(cancellationToken);

        // Aquí no se borra ningún archivo: hasta el COMMIT, la purga puede deshacerse y el Documento seguiría necesitándolo.
        // La clave se apunta en la misma transacción que suelta la referencia, para que un archivo que no llegue a borrarse
        // se pueda localizar aunque el proceso caiga justo después de confirmar.
        var archivos = new List<ArchivoPorBorrar>();
        foreach (var documento in documentos)
        {
            if (documento.ArchivoUrl is { } original)
            {
                var clave = ArchivoPendienteDeReferencia.FormaDelApunte(original);
                await registroArchivos.ApuntarAsync(tenantId, clave, cancellationToken);
                archivos.Add(new ArchivoPorBorrar(documento.Id, clave));
            }

            documento.Anonimizar(ahora);
        }

        // REC-036/DEC-34: la caché de extracción IA entra en el ciclo de vida del Documento aquí, no en el borrado lógico
        // reversible — ver el comentario de ExtraccionIaCacheDocumento.
        if (documentos.Count > 0)
            await extraccionIaCacheRepositorio.PurgarVinculadosADocumentosAsync(
                documentos.Select(d => d.Id).ToList(), cancellationToken);

        return new ResultadoAnonimizacion(documentos.Count, archivos, []);
    }

    /// <summary>
    /// Borra los archivos de lo que ya consta anonimizado y registra el resultado. Un archivo que otro Documento usa, o que no
    /// se puede comprobar, se conserva. Lo que no se borra no cuenta como suprimido: deja una <see cref="IncidenciaPurga"/>,
    /// una alerta y la clave apuntada en los archivos pendientes del Tenant.
    /// </summary>
    private async Task<int> BorrarArchivosAsync(Guid tenantId, Guid solicitudId, ResultadoAnonimizacion resultado)
    {
        // Sin el token de quien pidió la purga: ya está confirmada y dejarla a medias solo conservaría archivos de más.
        var cancellationToken = CancellationToken.None;
        var incidencias = new List<IncidenciaPurga>();
        foreach (var porClave in resultado.Archivos.GroupBy(a => a.Clave))
        {
            var (tipo, detalle) = await BorrarArchivoAsync(tenantId, porClave.Key, porClave.First().DocumentoId, cancellationToken);
            if (detalle is not null)
                incidencias.AddRange(porClave.Select(a => IncidenciaPurga.Crear(solicitudId, a.DocumentoId, tipo, detalle)));
        }

        if (incidencias.Count > 0)
            // La solicitud ya está ejecutada y nada reintenta el borrado: la alerta es el aviso inmediato y cada
            // IncidenciaPurga, el rastro durable.
            alertaOperativa.Emitir(
                $"Purga {solicitudId}: {incidencias.Count} documento(s) anonimizados conservan su archivo en el almacenamiento. " +
                $"Ids: {string.Join(", ", incidencias.Select(i => i.ObjetivoId))}.",
                NivelAlertaOperativa.Critica);

        // Si este guardado no llega, la solicitud queda ejecutada y sin resultado: no afirma que la supresión sea completa.
        var solicitud = await solicitudRepositorio.ObtenerPorIdAsync(solicitudId, cancellationToken)
            ?? throw new InvalidOperationException("La solicitud de purga ejecutada ya no está disponible.");
        foreach (var incidencia in incidencias)
            solicitudRepositorio.AgregarIncidencia(incidencia);
        solicitud.RegistrarResultadoEjecucion(
            resultado.Candidatos, resultado.Candidatos - incidencias.Count, incidencias.Count);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return resultado.Candidatos - incidencias.Count;
    }

    private IQueryable<Documento> DocumentosConPapelera(Guid tenantId) =>
        documentosContext.Documentos
            .IgnoreQueryFilters()
            .Where(d => d.TenantId == tenantId);

    private async Task<(TipoIncidenciaPurga Tipo, string? Detalle)> BorrarArchivoAsync(
        Guid tenantId, string clave, Guid documentoId, CancellationToken cancellationToken)
    {
        try
        {
            // El apunte sigue en la base tras el borrado. Un guardado que espere al candado tendrá que
            // comprobar que el archivo existe. Si ya tomó el apunte, la purga conserva el archivo.
            var conservado = true;
            await transaccion.EjecutarConRecuperacionAsync(async ct =>
            {
                conservado = true;
                if (!await registroArchivos.ReservarParaPurgaAsync(tenantId, clave, ct))
                    return Result.Exito();

                // Incluye la papelera y las claves con tramos intermedios que el almacén descarta.
                var separador = clave.IndexOf('/');
                var carpeta = separador < 0 ? clave : clave[..(separador + 1)];
                var nombre = separador < 0 ? clave : clave[separador..];
                if (await DocumentosConPapelera(tenantId).AnyAsync(d => d.ArchivoUrl == clave
                        || (d.ArchivoUrl != null && d.ArchivoUrl.StartsWith(carpeta) && d.ArchivoUrl.EndsWith(nombre)), ct))
                    return Result.Exito();

                await almacenamiento.EliminarAsync(clave, ct);
                conservado = false;
                return Result.Exito();
            }, cancellationToken);
            return conservado
                ? (TipoIncidenciaPurga.ArchivoEnUso, "El archivo se conserva porque sigue en uso.")
                : default;
        }
        catch (Exception ex)
        {
            // No se detiene el resto por un archivo. El log conserva el diagnóstico depurado y la incidencia, un motivo fijo.
            logger.LogError(
                "No se pudo borrar el archivo del documento {DocumentoId} tras la purga: queda apuntado como pendiente. {Diagnostico}",
                documentoId, DiagnosticoExcepcion.Describir(ex));
            return (TipoIncidenciaPurga.FalloEliminacionArchivo,
                "No se pudo eliminar el archivo del almacenamiento durante la purga.");
        }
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

        // Sin archivos: anonimizar un Trabajador no puede quedar a medias.
        return new ResultadoAnonimizacion(trabajadores.Count, [], idsTrabajadores);
    }
}
