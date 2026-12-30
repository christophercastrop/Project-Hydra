using CaeManager.Domain.Common;
using CaeManager.Application.Common;
using System.Net;
using CaeManager.Application.Centros;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Documentos;
using CaeManager.Application.Documentos.PaqueteDocumental;
using CaeManager.Application.Empresas;
using CaeManager.Application.Plantillas;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Visitas.PaqueteDocumental;

public class PaqueteDocumentalVisitaService(
    IVisitasQueryContext visitasContext,
    ICentrosQueryContext centrosContext,
    IDocumentosQueryContext documentosContext,
    ITiposDocumentoQueryContext tiposDocumentoContext,
    IEmpresasQueryContext empresasContext,
    ITrabajadoresQueryContext trabajadoresContext,
    IPlantillasQueryContext plantillasContext,
    IConversacionRepository conversacionRepositorio,
    IFileStorageService almacenamiento,
    IRegistroAccesoDocumentoSensibleService registroAcceso,
    IAlcanceDatosService alcanceDatos,
    MemoriasDeAutorizacion memorias,
    IComunicacionesQueryContext comunicacionesContext,
    IUnitOfWork unitOfWork,
    IDescarteCambiosPendientes descarteCambios,
    ITransaccionDeComando transaccion,
    ILogger<PaqueteDocumentalVisitaService> logger) : IPaqueteDocumentalVisitaService
{
    private const string CambioDeDestino = "cambió de Cliente empresarial, de Empresa o de conexión desde que se autorizó";

    private sealed record Asistente(Guid Id, Guid? SubcontrataId, string Nombre, string Apellidos);

    /// <summary>Qué viajaría hoy y qué no, sin abrir ningún archivo.</summary>
    private sealed record SeleccionDeVisita(
        string CentroNombre, DateOnly FechaInicio, DateOnly FechaFin, int CuantosExcluidos, IReadOnlyList<string> VinculadosExcluidos,
        Dictionary<Guid, Asistente> Asistentes, Dictionary<Guid, string> RazonesSociales,
        IReadOnlyList<ArmadoPaqueteDocumental.Candidato> Candidatos, ArmadoPaqueteDocumental.Seleccion Seleccion,
        IReadOnlySet<(Guid? TrabajadorId, Guid? EmpresaId, Guid TipoDocumentoId)> HechosParaOtroCliente);

    /// <inheritdoc/>
    public async Task GenerarYEnviarAsync(Guid visitaId, DestinoPaqueteVisita destino, CancellationToken cancellationToken = default)
    {
        // Antes de armar nada: armar el paquete registra accesos a documentos sensibles.
        if (await MotivoParaNoUsarDestinoAsync(destino, cancellationToken) is { } rechazo)
        {
            AvisarSinAdjuntar(visitaId, destino.ConversacionId, rechazo);
            return;
        }

        var paquete = await ConstruirParaSalidaAsync(visitaId, false, destino.ConversacionId, null, cancellationToken);
        if (paquete is null) return;

        using var flujoZip = new MemoryStream(paquete.Contenido);
        var archivoUrlZip = await almacenamiento.GuardarAsync(flujoZip, paquete.NombreArchivo, cancellationToken);

        // Un correo que entra en el propio guardado choca con él: se vuelve a leer, a decidir y a guardar, una sola vez.
        if (!await AdjuntarAsync(visitaId, destino, paquete, archivoUrlZip, reintentarSiChoca: true, cancellationToken))
            await AdjuntarAsync(visitaId, destino, paquete, archivoUrlZip, reintentarSiChoca: false, cancellationToken);
    }

    /// <summary>
    /// Vuelve a autorizar la Conversación y guarda en ella el Mensaje con el zip; si no se puede, elimina el zip. False solo si
    /// el guardado chocó con otra escritura, no consta y <paramref name="reintentarSiChoca"/>: el zip se conserva para el reintento.
    /// </summary>
    private async Task<bool> AdjuntarAsync(
        Guid visitaId, DestinoPaqueteVisita destino, PaqueteDocumentalZip paquete, string archivoUrlZip,
        bool reintentarSiChoca, CancellationToken cancellationToken)
    {
        Conversacion? conversacion;
        string rechazo;
        try
        {
            (conversacion, rechazo) = await ReleerSiSigueSiendoLaAutorizadaAsync(destino, cancellationToken);
            // La Visita puede haberse cancelado mientras se preparaba o guardaba el ZIP,
            // incluso si la Conversación sigue siendo la misma. Comprobar en cada intento.
            if (conversacion is not null && !await visitasContext.Visitas
                    .AnyAsync(v => v.Id == visitaId && !v.EstaCancelada, cancellationToken))
                (conversacion, rechazo) = (null, "la Visita está cancelada o ya no está disponible");
        }
        catch
        {
            await EliminarZipAsync(visitaId, archivoUrlZip);
            throw;
        }

        if (conversacion is null)
        {
            AvisarSinAdjuntar(visitaId, destino.ConversacionId, rechazo);
            await EliminarZipAsync(visitaId, archivoUrlZip);
            return true;
        }

        var cuerpo =
            $"""
            <p>Adjuntamos automáticamente la documentación disponible en la plataforma para la visita en <strong>{WebUtility.HtmlEncode(paquete.CentroNombre)}</strong>
            del {paquete.FechaInicio:dd/MM/yyyy} al {paquete.FechaFin:dd/MM/yyyy} ({paquete.Documentos.Count} documento(s)).</p>
            """;

        if (paquete.Fuera.SinCoberturaHastaElFin.Count > 0)
            cuerpo += $"\n<p>No consta que estos documentos cubran hasta el último día de la visita: {WebUtility.HtmlEncode(Enumerar(paquete.Fuera.SinCoberturaHastaElFin))}.</p>";

        if (paquete.Fuera.SinArchivo.Count > 0)
            cuerpo += $"\n<p>No se han podido incluir, porque su archivo no se puede abrir: {WebUtility.HtmlEncode(Enumerar(paquete.Fuera.SinArchivo))}.</p>";

        if (paquete.Fuera.HechosParaOtroCliente.Count > 0)
            cuerpo += $"\n<p>No se han incluido, porque falta la copia hecha para este centro: {WebUtility.HtmlEncode(Enumerar(paquete.Fuera.HechosParaOtroCliente))}.</p>";

        // Añadirlo renueva la versión: si alguien reasigna o vincula la Conversación después de decidir, el guardado choca.
        var mensaje = conversacion.AgregarMensaje(
            DireccionMensaje.Saliente, conversacion.Canal, RemitentesSinEnvioReal.PaqueteAutomatico, cuerpo, esAutomatico: true);
        mensaje.AgregarAdjunto(paquete.NombreArchivo, "application/zip", paquete.Contenido.LongLength, archivoUrlZip);

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception ex)
        {
            // El Mensaje no puede quedar pendiente: otro guardado del circuito lo escribiría sin volver a decidir, y con el
            // zip ya eliminado.
            descarteCambios.DescartarCambiosPendientes();
            // Un guardado que falló pudo confirmarse igualmente: solo si no consta se reintenta o se elimina el zip.
            if (await PuedeConstarElMensajeAsync(visitaId, mensaje.Id)) throw;
            if (reintentarSiChoca && ex is DbUpdateConcurrencyException) return false;
            await EliminarZipAsync(visitaId, archivoUrlZip);
            throw;
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <c>Absorbida</c> no basta para saber si se vinculó: deja de ser cierta si después se reabre y recibe otro correo. Con
    /// cambios sin guardar no se decide: lo cargado no sería lo guardado.
    /// </remarks>
    public async Task<string?> MotivoParaNoUsarDestinoAsync(DestinoPaqueteVisita destino, CancellationToken cancellationToken = default)
    {
        if (conversacionRepositorio.TieneCambiosPendientes(destino.ConversacionId))
            return "tiene cambios sin guardar";

        memorias.Descartar();
        using var ambito = AmbitoComunicacionesSoloInbound.Fijar(await memorias.VolverAAcotarComunicacionesAsync(cancellationToken));

        var guardada = await conversacionRepositorio.ObtenerAnclaGuardadaAsync(destino.ConversacionId, cancellationToken);
        if (guardada is null)
            return "no existe";

        var conversacionDelMensaje = await comunicacionesContext.Mensajes
            .Where(m => m.Id == destino.MensajeOrigenId)
            .Select(m => (Guid?)m.ConversacionId)
            .FirstOrDefaultAsync(cancellationToken);
        var seVinculo = guardada.Absorbida || conversacionDelMensaje != destino.ConversacionId;
        var cambio = !destino.CoincideCon(guardada);

        // Si no, el circuito seguiría viendo la de antes, y con ella se rechazaría cualquier intento posterior.
        if (seVinculo || cambio)
            await conversacionRepositorio.ObtenerActualPorIdAsync(conversacionDelMensaje ?? destino.ConversacionId, cancellationToken);

        if (seVinculo)
            return "se vinculó a otra";
        if (!await alcanceDatos.ConversacionVisibleAsync(
                guardada.ClienteEmpresarialId, guardada.EmpresaId, guardada.ConexionIntegracionId, cancellationToken))
            return "está fuera del alcance de quien crea la Visita";
        return cambio ? CambioDeDestino : null;
    }

    /// <summary>
    /// La Conversación releída de la base, si todavía se le puede adjuntar el paquete que se armó para
    /// <paramref name="destino"/>. La versión no se compara aquí: que haya entrado otro correo no impide adjuntar. El ancla se
    /// lee después que la Conversación: lo que cambie entre las dos lecturas se rechaza aquí, y lo que cambie después lo
    /// detecta el guardado. La instancia releída se compara también, porque es la que se guarda.
    /// </summary>
    private async Task<(Conversacion? Conversacion, string Rechazo)> ReleerSiSigueSiendoLaAutorizadaAsync(
        DestinoPaqueteVisita destino, CancellationToken cancellationToken)
    {
        var conversacion = await conversacionRepositorio.ObtenerActualPorIdAsync(destino.ConversacionId, cancellationToken);
        if (conversacion is null)
            return (null, "no existe");

        if (await MotivoParaNoUsarDestinoAsync(destino, cancellationToken) is { } rechazo)
            return (null, rechazo);

        return DestinoPaqueteVisita.De(conversacion, destino.MensajeOrigenId) == destino ? (conversacion, string.Empty) : (null, CambioDeDestino);
    }

    private void AvisarSinAdjuntar(Guid visitaId, Guid conversacionId, string motivo) =>
        logger.LogWarning(
            "Visita {VisitaId}: el paquete documental no se adjunta a la conversación {ConversacionId}: {Motivo}.",
            visitaId, conversacionId, motivo);

    /// <summary>¿Consta en la base el Mensaje del paquete? Si no se puede comprobar, también es que sí: puede necesitar su zip.</summary>
    private async Task<bool> PuedeConstarElMensajeAsync(Guid visitaId, Guid mensajeId)
    {
        try
        {
            return await comunicacionesContext.Mensajes.AnyAsync(m => m.Id == mensajeId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                "Visita {VisitaId}: no se pudo comprobar si consta el mensaje del paquete documental ({TipoExcepcion}): se conserva el zip.",
                visitaId, ex.GetType().Name);
            return true;
        }
    }

    /// <summary>Best-effort y sin el token de la petición: si falla, el zip queda huérfano y consta, sin tapar el motivo real.</summary>
    private async Task EliminarZipAsync(Guid visitaId, string archivoUrlZip)
    {
        try
        {
            await almacenamiento.EliminarAsync(archivoUrlZip, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                "Visita {VisitaId}: no se pudo eliminar el zip del paquete documental que no se adjuntó ({TipoExcepcion}).",
                visitaId, ex.GetType().Name);
        }
    }

    /// <inheritdoc/>
    public async Task<LoQueNoViaja> LoQueNoViajaraAsync(Guid visitaId, CancellationToken cancellationToken = default)
    {
        return await SeleccionarAsync(visitaId, cancellationToken) is { } deLaVisita
            ? new LoQueNoViaja(
                [], await NombrarAsync(deLaVisita, Vencidos(deLaVisita), cancellationToken), [],
                await NombrarAsync(deLaVisita, SoloHechosParaOtroCliente(deLaVisita), cancellationToken))
            {
                SinCoberturaHastaElFin = await AvisarCoberturaAsync(deLaVisita,
                    deLaVisita.Seleccion.Enviar.Select(g => g[0].Id).ToHashSet(), cancellationToken)
            }
            : new LoQueNoViaja([], [], [], []);
    }

    private static List<(Guid? TrabajadorId, Guid? EmpresaId, Guid TipoDocumentoId)> Vencidos(SeleccionDeVisita deLaVisita)
    {
        // Una renuncia tampoco viaja, pero no es un vencimiento: la pantalla no puede decir de una persona que lo es.
        var conCopia = deLaVisita.Candidatos.Where(c => !c.EsRenuncia)
            .Select(c => (c.TrabajadorId, c.EmpresaId, c.TipoDocumentoId)).ToHashSet();
        return deLaVisita.Seleccion.SoloVencidos.Where(conCopia.Contains).ToList();
    }

    /// <summary>Lo que no viaja ni se dice ya vencido: la única copia que podría ir se generó para otro Cliente empresarial.</summary>
    private static List<(Guid? TrabajadorId, Guid? EmpresaId, Guid TipoDocumentoId)> SoloHechosParaOtroCliente(SeleccionDeVisita deLaVisita) =>
        deLaVisita.HechosParaOtroCliente
            .Except(deLaVisita.Seleccion.Enviar.Select(g => (g[0].TrabajadorId, g[0].EmpresaId, g[0].TipoDocumentoId)))
            .Except(Vencidos(deLaVisita))
            .ToList();

    private Task<IReadOnlyList<DocumentoFueraDelPaquete>> AvisarCoberturaAsync(
        SeleccionDeVisita visita, IReadOnlySet<Guid> elegidos, CancellationToken cancellationToken) =>
        NombrarAsync(visita, visita.Seleccion.Enviar.SelectMany(g => g)
            .Where(c => elegidos.Contains(c.Id) && c.SinCoberturaHastaElFin)
            .Select(c => (c.TrabajadorId, c.EmpresaId, c.TipoDocumentoId)).ToList(), cancellationToken);

    private async Task<IReadOnlyList<DocumentoFueraDelPaquete>> NombrarAsync(
        SeleccionDeVisita deLaVisita, IReadOnlyList<(Guid? TrabajadorId, Guid? EmpresaId, Guid TipoDocumentoId)> pares, CancellationToken cancellationToken)
    {
        if (pares.Count == 0)
            return [];

        var tipoIds = pares.Select(v => v.TipoDocumentoId).Distinct().ToList();
        var tipos = await tiposDocumentoContext.TiposDocumento
            .Where(t => tipoIds.Contains(t.Id))
            .Select(t => new { t.Id, t.Nombre })
            .ToDictionaryAsync(t => t.Id, t => t.Nombre, cancellationToken);

        return pares
            .Select(v => new DocumentoFueraDelPaquete(
                tipos.GetValueOrDefault(v.TipoDocumentoId, string.Empty),
                v.TrabajadorId is { } trabajadorId && deLaVisita.Asistentes.TryGetValue(trabajadorId, out var asistente)
                    ? $"{asistente.Nombre} {asistente.Apellidos}"
                    : deLaVisita.RazonesSociales.GetValueOrDefault(v.EmpresaId ?? Guid.Empty, string.Empty)))
            .OrderBy(v => v.Titular, StringComparer.CurrentCulture).ThenBy(v => v.TipoDocumento, StringComparer.CurrentCulture)
            .ToList();
    }

    private static string Enumerar(IEnumerable<DocumentoFueraDelPaquete> documentos) =>
        string.Join("; ", documentos.Select(d => $"{d.TipoDocumento} - {d.Titular}"));

    /// <summary>La única selección: la usan el zip y el aviso de lo que se queda fuera, para que no puedan discrepar.</summary>
    private async Task<SeleccionDeVisita?> SeleccionarAsync(Guid visitaId, CancellationToken cancellationToken)
    {
        var visita = await visitasContext.Visitas
            .Where(v => v.Id == visitaId && !v.EstaCancelada)
            .Select(v => new { v.Id, v.CentroId, v.FechaInicio, v.FechaFin })
            .FirstOrDefaultAsync(cancellationToken);

        if (visita is null) return null;

        var centro = await centrosContext.Centros
            .Where(c => c.Id == visita.CentroId)
            .ConIdDeClienteEmpresarial()
            .Select(c => new { c.Centro.Id, c.Centro.TenantId, c.Centro.Nombre, c.Centro.EmpresaId, c.ClienteEmpresarialId, c.Centro.GestionCae })
            .FirstOrDefaultAsync(cancellationToken);

        if (centro is null) return null;

        // P1-X2: un Centro sin gestión CAE no pide acreditación — no se le
        // envía documentación; la Visita se comunica con el aviso copiable
        // (ObtenerAvisoVisitaQuery).
        if (centro.GestionCae == Domain.Centros.ModalidadGestionCae.SinGestionCae)
        {
            logger.LogInformation("Visita {VisitaId}: el Centro no requiere gestión CAE, no se genera paquete documental.", visitaId);
            return null;
        }

        var trabajadorIdsDeLaVisita = await visitasContext.VisitasTrabajadores
            .Where(vt => vt.VisitaId == visitaId)
            .Select(vt => vt.TrabajadorId)
            .ToListAsync(cancellationToken);

        // Decisión del 2026-12-07: el vínculo con la Visita define quién asiste, con independencia
        // de la Asignación de Cartera. Se conserva la comprobación de Empresa para cada vinculado.
        Dictionary<Guid, Asistente> asistentes = trabajadorIdsDeLaVisita.Count == 0
            ? []
            : await trabajadoresContext.Trabajadores
                .Where(t => trabajadorIdsDeLaVisita.Contains(t.Id))
                .DeLaEmpresa(centro.EmpresaId, empresasContext)
                .Select(t => new Asistente(t.Id, t.SubcontrataId, t.Nombre, t.Apellidos))
                .ToDictionaryAsync(t => t.Id, cancellationToken);

        var trabajadorIds = asistentes.Keys.ToList();
        var excluidos = trabajadorIdsDeLaVisita.Except(trabajadorIds).ToList();
        IReadOnlyList<string> nombresExcluidos = excluidos.Count == 0
            ? []
            : await trabajadoresContext.Trabajadores
                .Where(t => excluidos.Contains(t.Id))
                .OrderBy(t => t.Apellidos).ThenBy(t => t.Nombre)
                .Select(t => t.Nombre + " " + t.Apellidos)
                .ToListAsync(cancellationToken);
        var empresasDeLaVisita = asistentes.Values.Select(t => t.SubcontrataId).OfType<Guid>()
            .Append(centro.EmpresaId).Distinct().ToList();
        var razonesSociales = await empresasContext.Empresas
            .Where(e => empresasDeLaVisita.Contains(e.Id))
            .Select(e => new { e.Id, e.RazonSocial })
            .ToDictionaryAsync(e => e.Id, e => e.RazonSocial, cancellationToken);
        var empresaIds = razonesSociales.Keys.ToList();

        // Decisión de Chris del 2026-12-26: lo que el Centro excluye no se le envía, sea de quien sea el documento.
        var tiposExcluidos = await tiposDocumentoContext.TiposDocumentoCentros
            .Where(tc => tc.CentroId == centro.Id && !tc.Incluido)
            .Select(tc => tc.TipoDocumentoId)
            .ToListAsync(cancellationToken);

        var candidatos = await documentosContext.Documentos.Operativos()
            .Where(d => d.ArchivoUrl != null && !tiposExcluidos.Contains(d.TipoDocumentoId)
                && ((d.EmpresaId != null && empresaIds.Contains(d.EmpresaId.Value) && d.TrabajadorId == null && d.VehiculoId == null)
                    || (d.TrabajadorId != null && trabajadorIds.Contains(d.TrabajadorId.Value))))
            .Select(d => new ArmadoPaqueteDocumental.Candidato(
                d.Id, d.TrabajadorId, d.EmpresaId, d.TipoDocumentoId, d.ArchivoUrl!, d.FechaEmision, d.EstadoVigencia, d.FechaVencimiento, d.CreadoEnUtc, d.EsRenuncia))
            .ToListAsync(cancellationToken);

        // Antes de elegir la copia: si no, la más reciente podría ser la de otro Cliente empresarial y taparía la buena.
        var control = await DocumentosHechosParaOtroCliente.FiltrarAsync(
            plantillasContext, centrosContext, trabajadoresContext, documentosContext, centro.TenantId,
            candidatos.Select(c => c.Id), centro.ClienteEmpresarialId, cancellationToken);
        var deOtro = control.Ajenos;
        candidatos = candidatos.Where(c => !control.FaltaFirma(c.Id))
            .Select(c => c with { Firma = control.Firmas.GetValueOrDefault(c.Id) }).ToList();
        var hechosParaOtro = candidatos.Where(c => deOtro.Contains(c.Id))
            .Select(c => (c.TrabajadorId, c.EmpresaId, c.TipoDocumentoId)).ToHashSet();
        candidatos.RemoveAll(c => deOtro.Contains(c.Id));

        var hoy = DiaDeNegocio.Hoy();
        var plazos = await tiposDocumentoContext.TiposDocumentoCentros
            .Where(tc => tc.CentroId == centro.Id && tc.Incluido && tc.PeriodicidadEspecialMeses != null)
            .Select(tc => new { tc.CentroId, tc.TipoDocumentoId, tc.PeriodicidadEspecialMeses })
            .ToDictionaryAsync(tc => tc.TipoDocumentoId, tc => tc.PeriodicidadEspecialMeses, cancellationToken);
        var enDestino = candidatos.Select(c => c.ParaDestino(plazos.GetValueOrDefault(c.TipoDocumentoId), hoy)).ToList();
        return new SeleccionDeVisita(
            centro.Nombre, visita.FechaInicio, visita.FechaFin, excluidos.Count, nombresExcluidos,
            asistentes, razonesSociales, enDestino,
            ArmadoPaqueteDocumental.Seleccionar(enDestino, hoy, visita.FechaFin), hechosParaOtro);
    }

    /// <inheritdoc/>
    public Task<PaqueteDocumentalZip?> ConstruirAsync(Guid visitaId, bool conIndiceDeNoIncluidos = false,
        Func<RevisionFirmas, Task<bool>>? confirmarFirmasAsync = null, CancellationToken cancellationToken = default) =>
        ConstruirParaSalidaAsync(visitaId, conIndiceDeNoIncluidos, null, confirmarFirmasAsync, cancellationToken);

    Task<PaqueteDocumentalZip?> IPaqueteDocumentalVisitaService.RearmarParaCompararAsync(Guid visitaId, CancellationToken cancellationToken) =>
        ArmarAsync(visitaId, false, null, cancellationToken);

    private async Task<PaqueteDocumentalZip?> ConstruirParaSalidaAsync(
        Guid visitaId, bool conIndiceDeNoIncluidos, Guid? conversacionAutomatica,
        Func<RevisionFirmas, Task<bool>>? confirmarFirmasAsync, CancellationToken cancellationToken)
    {
        var paquete = await ArmarAsync(visitaId, conIndiceDeNoIncluidos, conversacionAutomatica, cancellationToken);
        if (paquete is null) return null;

        // DEC-36. Solo la entrega cuenta como apertura y requiere el lote completo.
        return await RegistroSalidaPaquete.RegistrarAsync(transaccion, registroAcceso,
            paquete.Documentos.Select(d => d.DocumentoId), paquete.Revision, confirmarFirmasAsync, cancellationToken)
            ? paquete : null;
    }

    private async Task<PaqueteDocumentalZip?> ArmarAsync(
        Guid visitaId, bool conIndiceDeNoIncluidos, Guid? conversacionAutomatica, CancellationToken cancellationToken)
    {
        if (await SeleccionarAsync(visitaId, cancellationToken) is not { } deLaVisita)
            return null;

        var (asistentes, razonesSociales, candidatos, seleccion) =
            (deLaVisita.Asistentes, deLaVisita.RazonesSociales, deLaVisita.Candidatos, deLaVisita.Seleccion);

        if (deLaVisita.CuantosExcluidos > 0)
            logger.LogWarning(
                "Visita {VisitaId}: {Cantidad} trabajador(es) quedan fuera del paquete documental por no cumplir la comprobación de Empresa de la Visita.",
                visitaId, deLaVisita.CuantosExcluidos);

        if (SoloHechosParaOtroCliente(deLaVisita) is { Count: > 0 } soloDeOtro)
            logger.LogWarning(
                "Visita {VisitaId}: {Cantidad} documento(s) del paquete documental no se envían porque solo existen copias generadas para otro Cliente empresarial (tipo/titular): {Omitidos}.",
                visitaId, soloDeOtro.Count, string.Join(", ", soloDeOtro.Select(o => $"{o.TipoDocumentoId}/{o.TrabajadorId ?? o.EmpresaId}")));

        if (candidatos.Count == 0)
        {
            logger.LogInformation("Visita {VisitaId}: sin documentos de empresa/trabajadores disponibles, no se genera paquete documental.", visitaId);
            return null;
        }

        var gruposAEnviar = seleccion.Enviar;

        if (seleccion.SoloVencidos.Count > 0)
        {
            // Es una salida hacia un tercero: lo vencido no viaja, pero su ausencia no puede
            // ser silenciosa. Solo identificadores en el log — el nombre de un trabajador es
            // dato personal y el log no lo necesita.
            logger.LogWarning(
                "Visita {VisitaId}: {Cantidad} documento(s) del paquete documental no se envían porque solo existen copias vencidas (tipo/titular): {Omitidos}.",
                visitaId,
                seleccion.SoloVencidos.Count,
                string.Join(", ", seleccion.SoloVencidos.Select(o => $"{o.TipoDocumentoId}/{o.TrabajadorId ?? o.EmpresaId}")));
        }

        if (gruposAEnviar.Count == 0)
        {
            logger.LogWarning("Visita {VisitaId}: ningún documento vigente que enviar, no se genera paquete documental.", visitaId);
            return null;
        }

        // Un archivo por grupo. Antes de abrir ninguno: por encima del tope no se arma nada ni se registra ningún acceso.
        if (gruposAEnviar.Count > ArmadoPaqueteDocumental.MaximoArchivos)
            throw new PaqueteDocumentalDemasiadoGrandeException(gruposAEnviar.Count);

        var tiposDocumentoIds = gruposAEnviar.SelectMany(g => g).Select(d => d.TipoDocumentoId).Distinct().ToList();
        var nombresTipoDocumento = await tiposDocumentoContext.TiposDocumento
            .Where(t => tiposDocumentoIds.Contains(t.Id))
            .Select(t => new { t.Id, t.Nombre })
            .ToDictionaryAsync(t => t.Id, t => t.Nombre, cancellationToken);

        var zip = await ConstruirZipAsync(gruposAEnviar, nombresTipoDocumento, razonesSociales, asistentes, conIndiceDeNoIncluidos, cancellationToken);
        if (zip is null) throw new PaqueteDocumentalSinArchivosException(); // no tiene sentido ofrecer un zip vacío.
        var (zipBytes, incluidos, revision) = zip.Value;
        if (revision is not null && conversacionAutomatica is { } conversacionId)
        {
            // No hay nadie para confirmar. No adjuntar un paquete parcial ni contar aperturas que no se entregan.
            AvisarSinAdjuntar(visitaId, conversacionId,
                "Falta confirmar las firmas del paquete. Revísalo y envíalo desde la Visita.");
            return null;
        }

        var incluidosIds = incluidos.Select(i => i.DocumentoId).ToHashSet();
        var fuera = new LoQueNoViaja(
            deLaVisita.VinculadosExcluidos,
            await NombrarAsync(deLaVisita, Vencidos(deLaVisita), cancellationToken),
            await NombrarAsync(
                deLaVisita,
                gruposAEnviar.Where(g => !g.Any(c => incluidosIds.Contains(c.Id)))
                    .Select(g => (g[0].TrabajadorId, g[0].EmpresaId, g[0].TipoDocumentoId)).ToList(),
                cancellationToken),
            await NombrarAsync(deLaVisita, SoloHechosParaOtroCliente(deLaVisita), cancellationToken))
        {
            SinCoberturaHastaElFin = await AvisarCoberturaAsync(deLaVisita, incluidosIds, cancellationToken)
        };

        // Lo que consta es lo que de verdad viajó: si la copia sin confirmar elegida no se pudo abrir
        // y entró otra, no hay nada sin confirmar que avisar (y al revés).
        var sinConfirmarEnviados = incluidos
            .Select(i => candidatos.First(c => c.Id == i.DocumentoId))
            .Where(c => c.EstadoVigencia == EstadoVigenciaDocumento.SinConfirmar)
            .ToList();
        if (sinConfirmarEnviados.Count > 0)
        {
            // La copia enviada no está vencida, pero nadie ha confirmado hasta cuándo vale:
            // que conste, igual que lo omitido por vencido.
            logger.LogWarning(
                "Visita {VisitaId}: {Cantidad} documento(s) del paquete documental se envían sin vigencia confirmada (tipo/titular): {SinConfirmar}.",
                visitaId,
                sinConfirmarEnviados.Count,
                string.Join(", ", sinConfirmarEnviados.Select(o => $"{o.TipoDocumentoId}/{o.TrabajadorId ?? o.EmpresaId}")));
        }

        var nombreZip = $"documentacion-visita-{deLaVisita.CentroNombre.Replace(' ', '-')}-{deLaVisita.FechaInicio:yyyyMMdd}.zip";
        return new PaqueteDocumentalZip(nombreZip, zipBytes, incluidos, deLaVisita.CentroNombre, deLaVisita.FechaInicio, deLaVisita.FechaFin, fuera)
        {
            Revision = revision
        };
    }

    /// <summary>
    /// La regla de selección (vigentes, uno por titular y tipo, primero cobertura hasta el fin y luego emisión, nunca vencidos) y el armado del
    /// zip viven en <see cref="ArmadoPaqueteDocumental"/>, compartidos con el «Preparar paquete» de Empresa 360. Aquí solo se
    /// decide dónde va cada copia: «Trabajadores/» o «Empresa/», con el nombre «Tipo - titular». Lo usan el adjunto automático
    /// al buzón (<see cref="GenerarYEnviarAsync"/>) y la descarga manual del ZIP (<see cref="ConstruirAsync"/>), y los dos
    /// registran el acceso a lo sensible.
    /// </summary>
    private async Task<(byte[] Bytes, IReadOnlyList<DocumentoEnPaquete> Documentos, RevisionFirmas? Revision)?> ConstruirZipAsync(
        IReadOnlyList<IReadOnlyList<ArmadoPaqueteDocumental.Copia>> grupos,
        IReadOnlyDictionary<Guid, string> nombresTipoDocumento,
        IReadOnlyDictionary<Guid, string> razonesSociales,
        IReadOnlyDictionary<Guid, Asistente> asistentes,
        bool conIndiceDeNoIncluidos,
        CancellationToken cancellationToken)
    {
        var zip = await ArmadoPaqueteDocumental.ConstruirZipAsync(grupos, Ubicar, almacenamiento, logger, cancellationToken, MaximoBytesZip,
            conIndiceDeNoIncluidos ? omitidos => ArmadoPaqueteDocumental.IndiceDeNoIncluidos(omitidos.Select(g => Ubicar(g[0]).Nombre)) : null);

        if (zip is null) return null;
        return (zip.Value.Bytes, zip.Value.Documentos.Select(d => new DocumentoEnPaquete(d.DocumentoId, d.TipoDocumentoId)).ToList(), zip.Value.Revision);

        (string Carpeta, string Nombre) Ubicar(ArmadoPaqueteDocumental.Copia documento)
        {
            var tipoNombre = nombresTipoDocumento.GetValueOrDefault(documento.TipoDocumentoId, "Documento");
            if (documento.TrabajadorId is { } trabajadorId)
            {
                var trabajador = asistentes[trabajadorId];
                return ("Trabajadores", $"{tipoNombre} - {trabajador.Nombre} {trabajador.Apellidos}");
            }

            var empresa = documento.EmpresaId is { } empresaId ? razonesSociales[empresaId] : "Empresa";
            return ("Empresa", $"{tipoNombre} - {empresa}");
        }
    }

    /// <summary>El tope que se aplica; solo los tests lo bajan, para probar el corte sin armar 200 MiB.</summary>
    internal long MaximoBytesZip { get; init; } = ArmadoPaqueteDocumental.MaximoBytes;
}
