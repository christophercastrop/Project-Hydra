using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentValidation;
using MediatR;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos;
using CaeManager.Web.Features.Inbound.Validacion.Recursos;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Features.Inbound.Validacion;

/// <summary>
/// El puerto de validación sobre el backend de la demo mínima (DECISION_LOG 2026-11-17, opción b): la cola sale de
/// <see cref="ObtenerColaValidacionInboundQuery"/>, y Validar, Rechazar y Marcar incompleto, uno a uno, de
/// <see cref="RegistrarVeredictoInboundCommand"/>. En los certificados, <see cref="RegistrarEvidenciaInboundCommand"/>
/// registra la conclusión con copia o la devolución por fechas sin conclusión ni copia. Ambas decisiones son firmes. La autoridad la
/// decide Application en cada llamada. La cola, el documento y los veredictos
/// solo funcionan con <see cref="OpcionesValidacionInbound.Habilitado"/>, que enciende solo la clave
/// <c>Inbound:Validacion:Habilitado=true</c> en cualquier entorno (DECISION_LOG 2026-11-17, 2757bac y cc7e68e); apagada, todo
/// responde «no disponible» y no se lee nada.
/// La descarga del original (demo P6) es un enlace a <see cref="ArchivoValidacionInboundEndpoints"/>, que vuelve a decidir la
/// autoridad en cada petición. Para los demás documentos se registra el veredicto previo de B-22 (<see cref="RegistrarVeredictoInboundCommand"/>),
/// que se deshace en 10 s (<see cref="DeshacerVeredictoInboundCommand"/>) y se aplica al vencer ese plazo con la pantalla abierta o, si no, al leer la cola
/// (<see cref="MaterializarVeredictosInboundCommand"/>). Siguen sin estar disponibles el lote (B-27), la lectura con IA y su propuesta (B-24, B-26) y las páginas del visor.
///
/// <para>
/// Una fila de la cola es un par (contrato de acceso, Documento original): el mismo original puede estar pendiente en dos
/// contratos. La pantalla trabaja con un solo identificador, así que la fila lleva uno derivado del par
/// (<see cref="IdDeFila"/>) y este servicio, que vive en el circuito del usuario, recuerda a qué par corresponde. Ese
/// recuerdo no da autoridad: el Command vuelve a decidirla con el contrato y el Documento.
/// </para>
/// </summary>
public sealed class ServicioValidacionInboundConBackend(
    ISender mediator, IOptions<OpcionesValidacionInbound> opciones, IStringLocalizer<TextosValidacionInbound> textos,
    ILogger<ServicioValidacionInboundConBackend> logger, IStringLocalizerFactory localizadores,
    AperturasValidacionInbound aperturas, ICurrentUserService usuarioActual,
    IDisponibilidadDevolucionCertificado devoluciones)
    : IServicioValidacionInbound
{
    private const string RolEmpresaContratista = LogicaValidacionInbound.RolHabitualEmpresa;
    private readonly IStringLocalizer _textosContrato = localizadores.Create(typeof(TextosContratosAcceso));
    private string EmpresaNoDisponible => _textosContrato["EmpresaNoDisponible"].Value;

    /// <summary>La del motivo literal de la evidencia: más largo, el Command lo rechazaría.</summary>
    public const int LongitudMaximaExplicacion = EvidenciaInbound.LongitudMaximaMotivoRechazo;

    internal static string PrefijoFalta(string? etiqueta, IStringLocalizer textos) =>
        etiqueta is null or "Otro" ? string.Empty : $"{textos[etiqueta]}. ";

    // Mismo orden y mismos textos que la lista de motivos de la pantalla de validación.
    private static readonly IReadOnlyDictionary<string, CausaRechazoEvidenciaInbound> Causas =
        new Dictionary<string, CausaRechazoEvidenciaInbound>
        {
            ["Documento ilegible"] = CausaRechazoEvidenciaInbound.Ilegible,
            ["Documento equivocado"] = CausaRechazoEvidenciaInbound.DocumentoEquivocado,
            ["Datos erróneos"] = CausaRechazoEvidenciaInbound.DatosErroneos,
            ["Fuera de vigencia"] = CausaRechazoEvidenciaInbound.CaducadoAlPresentar,
            ["Firma o sello ausente"] = CausaRechazoEvidenciaInbound.FaltaFirmaOSello,
            ["Formato no admitido"] = CausaRechazoEvidenciaInbound.FormatoNoAdmitido,
            ["Otro"] = CausaRechazoEvidenciaInbound.Otro,
        };

    private Dictionary<Guid, DocumentoPendienteInboundDto> _filas = [];
    private TaskCompletionSource? _operacionEnCurso;

    // Va en el enlace de descarga de este circuito: distingue lo que abrió esta pantalla de lo que se abrió en otra.
    private readonly Guid _apertura = Guid.NewGuid();

    // Por Documento original y mientras viva el circuito: el recuerdo de AperturasValidacionInbound caduca, y sin él habría que
    // volver a pedir un archivo que esta pantalla ya recibió. Un conflicto tampoco lo borra: hasta recibir el archivo
    // nuevo, quien decide sigue teniendo el anterior.
    private readonly Dictionary<Guid, string> _entregadas = [];

    // Qué decía cada veredicto registrado en este circuito, para contestar al Deshacer; no da autoridad.
    private readonly Dictionary<Guid, VeredictoValidacion> _veredictos = [];

    public async Task<RespuestaValidacion<ColaValidacion>> ObtenerColaAsync(ConsultaCola? consulta = null, CancellationToken cancellationToken = default)
    {
        // Apagada, ni se lee: cada listado deja traza en el Tenant de la Empresa contratista, y sin veredicto posible esa
        // lectura entre Tenants no tendría para qué.
        if (!opciones.Value.Habilitado)
            return RespuestaValidacion<ColaValidacion>.NoDisponible;
        return await EnContextoAsync(async () =>
        {
            try
            {
                return await LeerPaginaAsync(consulta ?? new(), cancellationToken);
            }
            catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _filas = consulta?.DocumentoAbierto is { } abierto && _filas.TryGetValue(abierto, out var fila)
                    ? new() { [abierto] = fila }
                    : [];
                throw;
            }
        }, cancellationToken);
    }

    // El circuito comparte el contexto de EF. Un veredicto conserva la fila que se vio, espera
    // a la lectura en curso y deja que el Command vuelva a decidir la autorización.
    private async Task<T> EnContextoAsync<T>(Func<Task<T>> ejecutar, CancellationToken cancellationToken)
    {
        while (_operacionEnCurso is { } anterior)
            await anterior.Task.WaitAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var operacion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _operacionEnCurso = operacion;
        try
        {
            return await ejecutar();
        }
        finally
        {
            _operacionEnCurso = null;
            operacion.SetResult();
        }
    }

    private async Task<RespuestaValidacion<ColaValidacion>> LeerPaginaAsync(ConsultaCola consulta, CancellationToken cancellationToken)
    {
        // B-22: antes de listar, se aplican los veredictos cuya ventana de Deshacer ya pasó de los contratos de la cartera de
        // este Gestor CAE, suyos o de otro (DECISION_LOG 2026-12-12, opción A), en su contexto.
        // Un fallo al aplicarlos no impide ver la cola: el veredicto sigue en ventana y se reintenta en la siguiente lectura.
        try
        {
            await mediator.Send(new MaterializarVeredictosInboundCommand(), cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogError(error, "No se pudieron aplicar los veredictos Inbound vencidos antes de leer la cola de validación.");
        }
        var pendientes = await mediator.Send(new ObtenerColaValidacionInboundQuery(), cancellationToken);
        // S1. Solo se comparan las filas de esta lectura autorizada, antes de filtrar y paginar.
        // El nombre no identifica ni al Trabajador ni al requisito. Un certificado nunca genera el aviso.
        var ultimas = pendientes
            .Where(p => !p.SoloConclusionAptitud && p.TrabajadorId.HasValue && p.TipoDocumentoId.HasValue)
            .GroupBy(p => (p.ContratoAccesoId, p.TrabajadorId, p.TipoDocumentoId))
            .ToDictionary(g => g.Key, g => g.Max(p => p.SubidoUtc));
        var documentos = pendientes.Select(p => AFila(IdDeFila(p.ContratoAccesoId, p.DocumentoOrigenId), p,
            !p.SoloConclusionAptitud && ultimas.TryGetValue((p.ContratoAccesoId, p.TrabajadorId, p.TipoDocumentoId), out var ultima)
                && ultima > p.SubidoUtc)).ToList();
        // Sin lote (B-27) ni recuento del día.
        var pagina = LogicaValidacionInbound.Paginar(new ColaValidacion(documentos,
            HechosHoy: 0, TopeLote: 0, MuestraUnoDeCada: 1), consulta, TimeProvider.System.GetUtcNow());
        var conservar = pagina.Documentos.Select(d => d.Id).ToHashSet();
        if (consulta.DocumentoAbierto is { } abierto)
            conservar.Add(abierto);
        cancellationToken.ThrowIfCancellationRequested();
        _filas = pendientes.Zip(documentos).Where(par => conservar.Contains(par.Second.Id))
            .ToDictionary(par => par.Second.Id, par => par.First);
        return RespuestaValidacion<ColaValidacion>.Correcta(pagina);
    }

    public async Task<RespuestaValidacion<DocumentoAValidar>> ObtenerDocumentoAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (!opciones.Value.Habilitado)
            return RespuestaValidacion<DocumentoAValidar>.NoDisponible;
        if (!_filas.ContainsKey(id))
            await ObtenerColaAsync(new(Localizar: id), cancellationToken);
        if (!_filas.TryGetValue(id, out var fila))
            return RespuestaValidacion<DocumentoAValidar>.Rechazada(textos["NoEncontrado"]);
        var criterio = await EnContextoAsync(() => LeerCriterioAsync(fila, cancellationToken), cancellationToken);
        var documento = ADocumento(id, fila, criterio);
        if (fila.SoloConclusionAptitud)
        {
            try
            {
                var abierta = await EnContextoAsync(() => devoluciones.EstaAbiertaAsync(cancellationToken), cancellationToken);
                documento = documento with { DevolucionAbierta = abierta };
            }
            catch (Exception error) when (error is not (OperationCanceledException or UnauthorizedAccessException
                or AccesoListadoDenegadoException or ActoExcluidoDelEncargoException))
            {
                // Sin confirmación no se ofrece devolver. Transcribir la conclusión sigue disponible.
                logger.LogError("No se pudo comprobar la disponibilidad de la devolución de certificados. {Diagnostico}",
                    DiagnosticoExcepcion.Describir(error));
            }
        }
        return RespuestaValidacion<DocumentoAValidar>.Correcta(documento);
    }

    // El criterio orienta la revisión. Si no se puede leer, el documento se abre igual y la pantalla lo dice.
    private async Task<CriterioAceptacion> LeerCriterioAsync(DocumentoPendienteInboundDto fila, CancellationToken cancellationToken)
    {
        if (fila.TipoDocumentoId is not { } tipo)
            return new(string.Empty, []);
        try
        {
            var criterio = await mediator.Send(
                new ObtenerCriterioAceptacionInboundQuery(fila.ContratoAccesoId, tipo, fila.TrabajadorId), cancellationToken);
            return new(criterio?.Texto ?? string.Empty, [], SinEscribir: criterio is { Texto: null });
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(error, "No se pudo leer el criterio de aceptación de un documento por validar.");
            return new(string.Empty, []);
        }
    }

    public async Task<string?> ObtenerHuellaDescargadaAsync(Guid id) =>
        _filas.TryGetValue(id, out var fila) ? await HuellaDescargadaAsync(fila) : null;

    public async Task<string?> ObtenerHuellaPedidaAsync(Guid id) =>
        _filas.TryGetValue(id, out var fila) && await usuarioActual.ObtenerUsuarioActualIdAsync() is { } usuarioId
            ? aperturas.HuellaPedida(usuarioId, _apertura, fila.DocumentoOrigenId)
            : null;

    public async Task<string?> ObtenerHuellaEntregadaAsync(Guid id) =>
        _filas.TryGetValue(id, out var fila) ? await HuellaEntregadaAsync(fila) : null;

    private async Task<string?> HuellaEntregadaAsync(DocumentoPendienteInboundDto fila)
    {
        var documento = fila.DocumentoOrigenId;
        if (await usuarioActual.ObtenerUsuarioActualIdAsync() is { } usuarioId
            && aperturas.Entregada(usuarioId, _apertura, documento) is { } completa)
            _entregadas[documento] = completa;
        return _entregadas.GetValueOrDefault(documento);
    }

    public IDisposable AlCambiarDescarga(Action aviso) => aperturas.AlCambiar(_apertura, aviso);

    public async Task<bool> LecturaConfirmadaAsync(Guid id, string huella) =>
        _filas.TryGetValue(id, out var fila) && await usuarioActual.ObtenerUsuarioActualIdAsync() is { } usuario
        && aperturas.Visualizacion(usuario, _apertura, fila.DocumentoOrigenId, huella) is not null;

    private async Task<string?> HuellaDescargadaAsync(DocumentoPendienteInboundDto fila) =>
        await usuarioActual.ObtenerUsuarioActualIdAsync() is { } usuarioId
            ? aperturas.Huella(usuarioId, _apertura, fila.ContratoAccesoId, fila.DocumentoOrigenId)
            : null;

    public async Task<RespuestaValidacion<VeredictoRegistrado>> ValidarAsync(SolicitudValidar solicitud, CancellationToken cancellationToken = default)
    {
        if (!opciones.Value.Habilitado)
            return RespuestaValidacion<VeredictoRegistrado>.NoDisponible;
        if (!_filas.TryGetValue(solicitud.Id, out var fila))
            return NoEncontrado();
        // La cola puede haberse refrescado mientras el visor seguía abierto.
        if (fila.TrabajadorId.HasValue
            ? solicitud.IdentidadVista?.CoincideCon(fila.Identificador) != true
            : solicitud.IdentidadVista is not null)
            return ConflictoOriginal();
        // Las fechas vistas deben coincidir con la cola. El comando las vuelve a comparar con el original.
        if (solicitud.Emision is not { } emision || emision != fila.FechaEmision || solicitud.Vencimiento != fila.FechaVencimiento)
            return ConflictoOriginal();
        if (solicitud.DestinosAdicionales.Count > 0)
            return RespuestaValidacion<VeredictoRegistrado>.Rechazada(textos["DestinosNoDisponibles"]);

        return await RegistrarAsync(fila, solicitud.Id, new FechasDocumentoVistas(emision, solicitud.Vencimiento),
            solicitud.Conclusion, solicitud.HuellaConclusion, solicitud.HuellaVista, rechazo: null, VeredictoValidacion.Validado, cancellationToken,
            revision: solicitud.Revision, identidadVista: solicitud.IdentidadVista);
    }

    public Task<RespuestaValidacion<VeredictoRegistrado>> RechazarAsync(SolicitudRechazar solicitud, CancellationToken cancellationToken = default) =>
        RegistrarRechazoAsync(solicitud.Id, solicitud.Motivo, solicitud.Explicacion, solicitud.Emision, solicitud.Vencimiento,
            solicitud.HuellaVista, solicitud.Revision, incompleto: false, cancellationToken);

    public async Task<RespuestaValidacion<VeredictoRegistrado>> DevolverCertificadoAsync(
        SolicitudDevolverCertificado solicitud, CancellationToken cancellationToken = default)
    {
        if (!opciones.Value.Habilitado)
            return RespuestaValidacion<VeredictoRegistrado>.NoDisponible;
        if (!_filas.TryGetValue(solicitud.Id, out var fila) || !fila.SoloConclusionAptitud)
            return NoEncontrado();
        if (solicitud.Emision is not { } emision || emision != fila.FechaEmision || solicitud.Vencimiento != fila.FechaVencimiento)
            return ConflictoOriginal();
        return await RegistrarAsync(fila, solicitud.Id, new FechasDocumentoVistas(emision, solicitud.Vencimiento), conclusion: null,
            solicitud.HuellaVista, huellaVista: null, rechazo: null, VeredictoValidacion.Rechazado, cancellationToken,
            new DevolucionCertificadoInbound(solicitud.Motivo, solicitud.DeclaraQueNoDiceNoApto), solicitud.Revision);
    }

    public Task<RespuestaValidacion<VeredictoRegistrado>> MarcarIncompletoAsync(SolicitudMarcarIncompleto solicitud, CancellationToken cancellationToken = default) =>
        RegistrarRechazoAsync(solicitud.Id, solicitud.Falta, solicitud.Explicacion, solicitud.Emision, solicitud.Vencimiento,
            solicitud.HuellaVista, solicitud.Revision, incompleto: true, cancellationToken);

    private async Task<RespuestaValidacion<VeredictoRegistrado>> RegistrarRechazoAsync(
        Guid id, string opcion, string explicacion, DateOnly? emision, DateOnly? vencimiento,
        string? huellaVista, RevisionValidacionInbound revision, bool incompleto, CancellationToken cancellationToken)
    {
        if (!opciones.Value.Habilitado)
            return RespuestaValidacion<VeredictoRegistrado>.NoDisponible;
        if (!_filas.TryGetValue(id, out var fila))
            return NoEncontrado();
        if (fila.SoloConclusionAptitud)
            return RespuestaValidacion<VeredictoRegistrado>.Rechazada(
                textos[incompleto ? "IncompletoSoloConclusion" : "RechazoNoDisponibleSoloConclusion"]);

        var prefijo = string.Empty;
        CausaRechazoEvidenciaInbound causa;
        if (incompleto)
        {
            var etiqueta = SolicitudMarcarIncompleto.EtiquetaDe(opcion);
            if (etiqueta is null)
                return RespuestaValidacion<VeredictoRegistrado>.Rechazada(textos["EligeFalta"]);
            causa = CausaRechazoEvidenciaInbound.Incompleto;
            prefijo = PrefijoFalta(etiqueta, textos);
        }
        else if (!Causas.TryGetValue(opcion, out causa))
            return RespuestaValidacion<VeredictoRegistrado>.Rechazada(textos["EligeMotivo"]);

        if (string.IsNullOrWhiteSpace(explicacion))
            return RespuestaValidacion<VeredictoRegistrado>.Rechazada(textos[incompleto ? "ExplicaFalta" : "ExplicaCorreccion"]);
        var motivo = prefijo + explicacion.Trim();
        if (motivo.Length > LongitudMaximaExplicacion)
            return RespuestaValidacion<VeredictoRegistrado>.Rechazada(
                textos["ExplicacionLarga", LongitudMaximaExplicacion - prefijo.Length]);
        if (emision is null || emision != fila.FechaEmision || vencimiento != fila.FechaVencimiento)
            return ConflictoOriginal();

        return await RegistrarAsync(
            fila, id, new FechasDocumentoVistas(emision.Value, vencimiento), conclusion: null, huellaConclusion: null, huellaVista,
            new RechazoInicialEvidenciaInbound(causa, motivo), incompleto ? VeredictoValidacion.Incompleto : VeredictoValidacion.Rechazado,
            cancellationToken, revision: revision);
    }

    public async Task<RespuestaValidacion<VeredictoRegistrado>> DeshacerAsync(Guid veredictoId, CancellationToken cancellationToken = default)
    {
        if (!opciones.Value.Habilitado)
            return RespuestaValidacion<VeredictoRegistrado>.NoDisponible;
        Result resultado;
        try
        {
            resultado = await EnContextoAsync(
                () => mediator.Send(new DeshacerVeredictoInboundCommand(veredictoId), cancellationToken), cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // Pudo fallar antes o después de guardar: la pantalla lo comprueba.
            logger.LogError(error, "No se pudo deshacer un veredicto de validación Inbound.");
            return RespuestaValidacion<VeredictoRegistrado>.NoDisponible;
        }

        // El documento vuelve a la cola: la pantalla la relee al reabrirlo.
        return resultado.EsFallido
            ? RespuestaValidacion<VeredictoRegistrado>.Rechazada(resultado.Error.Mensaje)
            : RespuestaValidacion<VeredictoRegistrado>.Correcta(new VeredictoRegistrado(veredictoId, _veredictos.GetValueOrDefault(veredictoId), Deshacible: false));
    }

    public async Task<AplicacionVeredicto> AplicarVencidoAsync(Guid veredictoId)
    {
        if (!opciones.Value.Habilitado)
            return AplicacionVeredicto.SinComprobar;
        return await EnContextoAsync(async () =>
        {
            try
            {
                await mediator.Send(new MaterializarVeredictosInboundCommand(veredictoId));
            }
            catch (Exception error)
            {
                logger.LogError(error, "No se pudo aplicar un veredicto Inbound al vencer su plazo de Deshacer.");
            }

            try
            {
                // Lo que se enseña sale del estado guardado, no de que la orden anterior terminara sin error. «Deshecho» no se
                // espera aquí, porque la pantalla solo pregunta por lo que no se deshizo: tampoco se afirma nada.
                return await mediator.Send(new ObtenerEstadoVeredictoInboundQuery(veredictoId)) switch
                {
                    EstadoVeredictoInbound.Materializado => AplicacionVeredicto.Aplicado,
                    EstadoVeredictoInbound.EnVentana => AplicacionVeredicto.Pendiente,
                    EstadoVeredictoInbound.Descartado => AplicacionVeredicto.Descartado,
                    _ => AplicacionVeredicto.SinComprobar
                };
            }
            catch (Exception error)
            {
                logger.LogError(error, "No se pudo comprobar en qué quedó un veredicto Inbound al vencer su plazo de Deshacer.");
                return AplicacionVeredicto.SinComprobar;
            }
        }, CancellationToken.None);
    }

    public async Task<RespuestaValidacion<VeredictosSinAplicarInboundDto>> ObtenerSinAplicarAsync(int tramos = 1, CancellationToken cancellationToken = default) =>
        opciones.Value.Habilitado
            ? RespuestaValidacion<VeredictosSinAplicarInboundDto>.Correcta(await EnContextoAsync(
                () => mediator.Send(new ObtenerVeredictosSinAplicarInboundQuery(tramos), cancellationToken), cancellationToken))
            : RespuestaValidacion<VeredictosSinAplicarInboundDto>.NoDisponible;

    public async Task<RespuestaValidacion<CierreVeredictoInbound?>> CerrarSinAplicarAsync(Guid veredictoId)
    {
        if (!opciones.Value.Habilitado)
            return RespuestaValidacion<CierreVeredictoInbound?>.NoDisponible;
        return await EnContextoAsync(async () =>
        {
            try
            {
                var resultado = await mediator.Send(new CerrarVeredictoInboundCommand(veredictoId));
                return resultado.EsExitoso
                    ? RespuestaValidacion<CierreVeredictoInbound?>.Correcta(resultado.Valor)
                    : RespuestaValidacion<CierreVeredictoInbound?>.Rechazada(TextoNoSeCierra(resultado.Error));
            }
            catch (Exception error)
            {
                logger.LogError("No se pudo cerrar un veredicto Inbound sin aplicar. {Diagnostico}", DiagnosticoExcepcion.Describir(error));
            }

            try
            {
                // Pudo fallar después de guardar: lo que se dice sale del estado guardado.
                return await mediator.Send(new ObtenerEstadoVeredictoInboundQuery(veredictoId)) switch
                {
                    EstadoVeredictoInbound.Materializado => RespuestaValidacion<CierreVeredictoInbound?>.Correcta(CierreVeredictoInbound.Aplicado),
                    EstadoVeredictoInbound.Descartado => RespuestaValidacion<CierreVeredictoInbound?>.Correcta(CierreVeredictoInbound.Cerrado),
                    EstadoVeredictoInbound.EnVentana => RespuestaValidacion<CierreVeredictoInbound?>.Rechazada(textos["SinAplicarErrorCierre"]),
                    _ => RespuestaValidacion<CierreVeredictoInbound?>.Rechazada(textos["SinAplicarSinComprobar"])
                };
            }
            catch (Exception error)
            {
                logger.LogError("No se pudo comprobar en qué quedó un veredicto Inbound que se pidió cerrar. {Diagnostico}", DiagnosticoExcepcion.Describir(error));
                return RespuestaValidacion<CierreVeredictoInbound?>.Rechazada(textos["SinAplicarSinComprobar"]);
            }
        }, CancellationToken.None);
    }

    private string TextoNoSeCierra(Error error) =>
        error == VeredictoInboundErrores.SubidoPorQuienCierra ? textos["SinAplicarSubidoPorTi"]
        : error == VeredictoInboundErrores.CierraQuienValidoOAdministrador ? textos["SinAplicarSoloValidadorOAdministrador"]
        : error == VeredictoInboundErrores.NoSePuedeCerrar ? textos["SinAplicarNoSePuede"]
        : error == VeredictoInboundErrores.NoEncontrado ? textos["SinAplicarYaResuelta"]
        : error.Mensaje;

    // shortcut: lote sin conectar, conectar cuando B-26 acredite la elegibilidad y se confirme la revisión del original completo.
    public Task<RespuestaValidacion<LoteRegistrado>> ValidarLoteAsync(IReadOnlyList<Guid> documentoIds, CancellationToken cancellationToken = default) =>
        Task.FromResult(RespuestaValidacion<LoteRegistrado>.NoDisponible);

    // shortcut: Deshacer sin conectar, conectar al recibir el comprobante del lote tras revisar el original completo.
    public Task<RespuestaValidacion<LoteRegistrado>> DeshacerLoteAsync(Guid loteId, CancellationToken cancellationToken = default) =>
        Task.FromResult(RespuestaValidacion<LoteRegistrado>.NoDisponible);

    /// <summary>Identificador estable de la fila (contrato de acceso, Documento original); no se invierte, se recuerda.</summary>
    public static Guid IdDeFila(Guid contratoAccesoId, Guid documentoOrigenId)
    {
        Span<byte> par = stackalloc byte[32];
        contratoAccesoId.TryWriteBytes(par[..16]);
        documentoOrigenId.TryWriteBytes(par[16..]);
        return new Guid(SHA256.HashData(par)[..16]);
    }

    private async Task<RespuestaValidacion<VeredictoRegistrado>> RegistrarAsync(
        DocumentoPendienteInboundDto fila, Guid id, FechasDocumentoVistas fechasVistas,
        ConclusionAptitud? conclusion, string? huellaConclusion, string? huellaVista, RechazoInicialEvidenciaInbound? rechazo, VeredictoValidacion veredicto,
        CancellationToken cancellationToken, DevolucionCertificadoInbound? devolucion = null,
        RevisionValidacionInbound revision = default, NumeroIdentidadVisto? identidadVista = null)
    {
        if (fila.TipoDocumentoId is not { } tipoId)
            return RespuestaValidacion<VeredictoRegistrado>.Rechazada(
                textos["TipoFueraDeCatalogo", fila.TipoDocumentoNombre]);
        if (fila.SoloConclusionAptitud && devolucion is null && (conclusion is null || !Enum.IsDefined(conclusion.Value)))
            return RespuestaValidacion<VeredictoRegistrado>.Rechazada(textos["AptitudConConclusion"]);
        if (!fila.SoloConclusionAptitud && conclusion is not null)
            return RespuestaValidacion<VeredictoRegistrado>.Rechazada(textos["NoEncontrado"]);
        // La conclusión solo vale para el archivo con el que se eligió. Si después se empezó a descargar otro, se vuelve a elegir.
        if (fila.SoloConclusionAptitud && (huellaConclusion is null || huellaConclusion != await HuellaDescargadaAsync(fila)))
            return RepetirConclusion();
        // El veredicto ordinario, igual: solo vale para el último archivo que esta pantalla recibió completo.
        if (!fila.SoloConclusionAptitud)
        {
            var entregada = await HuellaEntregadaAsync(fila);
            if (entregada is null)
                return RespuestaValidacion<VeredictoRegistrado>.Rechazada(textos["DescargaSinTerminar"]);
            // Ha llegado otro archivo y la pantalla todavía no lo sabía al decidir.
            if (entregada != huellaVista)
                return RespuestaValidacion<VeredictoRegistrado>.Rechazada(textos["ArchivoNuevo"]);
        }

        if (!revision.Admite(veredicto == VeredictoValidacion.Validado))
            return RespuestaValidacion<VeredictoRegistrado>.Rechazada(textos["RevisionInvalida"]);
        VisualizacionInbound? visualizacion = null;
        if (rechazo is null)
        {
            var autor = await usuarioActual.ObtenerUsuarioActualIdAsync();
            var huella = fila.SoloConclusionAptitud ? huellaConclusion : huellaVista;
            if (autor is { } usuario && huella is not null)
                visualizacion = aperturas.Visualizacion(usuario, _apertura, fila.DocumentoOrigenId, huella);
            if (visualizacion is null)
                return RespuestaValidacion<VeredictoRegistrado>.Rechazada(textos["AbrirEnVisor"]);
        }

        // Consultar el papel y el sello antes de guardar. Si fallan, todavía se puede repetir la decisión.
        var seAplicaSolo = await SeAplicaSoloAsync(fila, rechazo);
        Result<Guid> resultado;
        try
        {
            IRequest<Result<Guid>> comando = fila.SoloConclusionAptitud
                ? new RegistrarEvidenciaInboundCommand(fila.ContratoAccesoId, fila.DocumentoOrigenId, tipoId, conclusion, fechasVistas,
                    HuellaVista: huellaConclusion, Devolucion: devolucion)
                { Visualizacion = visualizacion, Revision = revision, IdentidadVista = identidadVista }
                : new RegistrarVeredictoInboundCommand(fila.ContratoAccesoId, fila.DocumentoOrigenId, tipoId, fechasVistas, huellaVista, rechazo)
                { Visualizacion = visualizacion, Revision = revision, IdentidadVista = identidadVista };
            resultado = await EnContextoAsync(() => mediator.Send(comando, cancellationToken), cancellationToken);
        }
        catch (ValidationException ex)
        {
            // La validación del Command (ValidationBehavior) se dice en la pantalla, no cae al límite de errores.
            return RespuestaValidacion<VeredictoRegistrado>.Rechazada(string.Join(" ", ex.Errors.Select(e => e.ErrorMessage)));
        }
        // D-12: el bloqueo lo decide el Command; aquí solo se dice en el idioma de la pantalla.
        if (resultado.EsFallido)
        {
            // Al reabrir el documento tras un conflicto se relee el original desde la cola.
            if (resultado.Error.Codigo == ConcurrenciaOptimista.CodigoConflicto)
            {
                _filas.Remove(id);
                return ConflictoOriginal();
            }
            if (resultado.Error == VeredictoInboundErrores.ArchivoNoExaminado)
            {
                _filas.Remove(id);
                return RespuestaValidacion<VeredictoRegistrado>.Rechazada(textos["ArchivoNoExaminado"]) with { EsConflicto = true };
            }
            // Una lectura anterior impide devolverlo, también si es de otro contrato: el texto del Command habla solo de este.
            if (devolucion is not null && resultado.Error.Equals(EvidenciaInboundErrores.YaRegistrada))
                return RespuestaValidacion<VeredictoRegistrado>.Rechazada(textos["DevolucionNoDisponible"]);
            // El original cambió en el Tenant de la Empresa contratista después de la descarga.
            if (resultado.Error == EvidenciaInboundErrores.OriginalNoExaminado)
                return RepetirConclusion();
            return RespuestaValidacion<VeredictoRegistrado>.Rechazada(MensajeDeFallo(resultado.Error, fila.SoloConclusionAptitud));
        }

        _filas.Remove(id);
        // Solo el veredicto previo tiene ventana de Deshacer y se aplica después de que venza.
        if (!fila.SoloConclusionAptitud)
            _veredictos[resultado.Valor] = veredicto;
        return RespuestaValidacion<VeredictoRegistrado>.Correcta(
            new VeredictoRegistrado(resultado.Valor, veredicto, Deshacible: !fila.SoloConclusionAptitud,
                SeAplicaSolo: seAplicaSolo && SigueEncendida())
            {
                EfectivoDesdeUtc = (resultado as ResultadoVeredictoInbound)?.EfectivoDesdeUtc
            });
    }

    // La configuración puede cambiar durante el guardado. Un fallo al releerla no invalida una decisión ya registrada.
    private bool SigueEncendida()
    {
        try
        {
            return opciones.Value.AplicarEnServidor;
        }
        catch (Exception error)
        {
            logger.LogWarning("No se pudo confirmar la aplicación de la decisión en el servidor. {Diagnostico}",
                DiagnosticoExcepcion.Describir(error));
            return false;
        }
    }

    // Lo mismo que toma AplicacionDecisionesInboundHostedService: solo Validar, solo de quien es del Tenant propietario y solo
    // si su sesión trae el sello de seguridad. Lo demás se aplica al volver a la cola, y así se dice.
    private async Task<bool> SeAplicaSoloAsync(DocumentoPendienteInboundDto fila, RechazoInicialEvidenciaInbound? rechazo) =>
        opciones.Value.AplicarEnServidor && !fila.SoloConclusionAptitud && rechazo is null
        && await usuarioActual.ObtenerPapelActivoAsync() == PapelActivo.TenantDeOrigen
        && await usuarioActual.ObtenerHuellaSelloDeLaSesionAsync() is not null;

    // Estos fallos se dicen con el texto de la pantalla (es y ca-ES); el resto, con el del Command.
    private string MensajeDeFallo(Error error, bool soloConclusion)
    {
        // Con la pantalla ya abierta: lo cerró otra persona, se perdió el acceso o el Centro se dio de baja. No se dice cuál.
        if (error == EvidenciaInboundErrores.NoEncontrada) return textos["DecisionNoEncontrada"];
        if (error == EvidenciaInboundErrores.DevolucionCerrada) return textos["DevolucionCerrada"];
        if (error == EvidenciaInboundErrores.EmisionFutura) return textos["EmisionFutura"];
        if (error == EvidenciaInboundErrores.ValidaLoQueSubio) return textos["SubidoPorTi"];
        if (error == EvidenciaInboundErrores.CertificadoSinTipoPropio) return textos["CertificadoSinTipoPropio"];
        if (error == EvidenciaInboundErrores.CertificadoSinTipoDeOrigen)
            return textos["CertificadoSinTipoDeOrigen", TipoDocumento.NombreCertificadoAptitud];
        if (error == EvidenciaInboundErrores.ValidarBajoImpersonacionNoDisponible)
            return soloConclusion ? textos["TranscripcionBajoImpersonacion"] : textos["ValidarBajoImpersonacion"];
        return error.Mensaje;
    }

    private RespuestaValidacion<VeredictoRegistrado> ConflictoOriginal() =>
        RespuestaValidacion<VeredictoRegistrado>.Rechazada(textos["ConflictoOriginal"]) with { EsConflicto = true };

    private RespuestaValidacion<VeredictoRegistrado> RepetirConclusion() =>
        RespuestaValidacion<VeredictoRegistrado>.Rechazada(textos["CertificadoNoExaminado"]) with { RepetirConclusion = true };

    private RespuestaValidacion<VeredictoRegistrado> NoEncontrado() =>
        RespuestaValidacion<VeredictoRegistrado>.Rechazada(textos["NoEncontrado"]);

    private static EntidadValidable Entidad(DocumentoPendienteInboundDto fila) =>
        fila.TrabajadorId is null ? EntidadValidable.Empresa : EntidadValidable.Trabajador;

    private DocumentoPorValidar AFila(Guid id, DocumentoPendienteInboundDto fila, bool hayOtraMasReciente) =>
        new(id, fila.TipoDocumentoNombre, Entidad(fila), fila.Titular ?? EmpresaNoDisponible, fila.Identificador ?? "—",
            fila.EmpresaContratista ?? EmpresaNoDisponible,
            RolEmpresaContratista, [fila.Centro], fila.SubidoUtc, fila.FechaEmision, fila.FechaVencimiento,
            ResultadoLectura.SinDetectar, DatosAfectados: 0, Propio: fila.SubidoPorQuienValida)
        {
            EsNuevaVersion = fila.NuevaVersionEnRevision,
            HayOtraMasReciente = hayOtraMasReciente,
            ValidacionDescartada = fila.ValidacionDescartada,
            ContratoAccesoId = fila.ContratoAccesoId,
            TrabajadorId = fila.TrabajadorId
        };

    private DocumentoAValidar ADocumento(Guid id, DocumentoPendienteInboundDto fila, CriterioAceptacion criterio) =>
        new(id, fila.TipoDocumentoNombre, Entidad(fila), fila.Titular ?? EmpresaNoDisponible, fila.Identificador ?? "—",
            fila.EmpresaContratista ?? EmpresaNoDisponible,
            RolEmpresaContratista, fila.CifEmpresaContratista ?? "—", [fila.Centro], fila.SubidoUtc,
            Origen: "Empresa contratista", Requisito: fila.TipoDocumentoNombre, NombreArchivo: fila.TipoDocumentoNombre,
            UrlDescarga: ArchivoValidacionInboundEndpoints.Ruta(fila.ContratoAccesoId, fila.DocumentoOrigenId, _apertura), Paginas: [], DatosAVerificar: DatosDeLaFicha(fila), Chequeos: [], criterio,
            fila.FechaEmision, fila.FechaVencimiento, VigenciaMeses: null, Vigencia(fila.FechaVencimiento), Anteriores: null,
            Destinos: [], Propuesta: null, NotaSinPropuesta: textos["SinPropuesta"],
            MotivoRechazoSugerido: string.Empty, FaltaSugerida: string.Empty, ExplicacionSugerida: string.Empty,
            Propio: fila.SubidoPorQuienValida, SoloConclusionAptitud: fila.SoloConclusionAptitud)
        {
            IdentidadVista = fila.TrabajadorId is null ? null : new(fila.Identificador),
            EsNuevaVersion = fila.NuevaVersionEnRevision,
            ContratoAccesoId = fila.ContratoAccesoId,
            RevisionesAnteriores = fila.Anteriores.Where(a => a.RevisionInicial.HasValue)
                .Select(a => new RevisionAnterior(a.FechaEmision, a.RevisionInicial!.Value)).ToArray()
        };

    // Sin lectura con IA solo se conoce el lado de la ficha: el titular y su identificador, para que el Gestor CAE sepa de
    // quién es el documento. El lado del documento queda «No detectado», que es lo que hay.
    private IReadOnlyList<DatoAVerificar> DatosDeLaFicha(DocumentoPendienteInboundDto fila)
    {
        string nota = textos["NotaSinLectura"];
        var titular = new DatoAVerificar("titular", fila.TrabajadorId is null ? textos["EtiquetaEmpresa"] : textos["EtiquetaTrabajador"],
            fila.Titular ?? EmpresaNoDisponible,
            ValorDocumento: null, ResultadoLectura.SinDetectar, nota, Pagina: null);
        return fila.Identificador is { } identificador
            ? [titular, new DatoAVerificar("identificador", fila.TrabajadorId is null ? textos["EtiquetaCif"] : textos["EtiquetaDniNie"], identificador,
                ValorDocumento: null, ResultadoLectura.SinDetectar, nota, Pagina: null)]
            : [titular];
    }

    private static EstadoVigenciaValidacion Vigencia(DateOnly? vencimiento) =>
        vencimiento is { } fecha && fecha < DiaDeNegocio.Hoy() ? EstadoVigenciaValidacion.Vencido : EstadoVigenciaValidacion.Vigente;
}
