using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.HerramientasPdf;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.AutorizacionesLectura.Commands.SubirDocumentoRequerimientoTec;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Web.Documentos;
using CaeManager.Web.Documentos.Recursos;
using CaeManager.Web.Features.Inbound.TenantTec.Recursos;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;

namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

/// <summary>
/// Subida del Tenant TEC a un requerimiento con datos reales (demo Inbound, P2). La pantalla manda el Id del requerimiento;
/// aquí se busca su clave (contrato de acceso, tipo de documento, sujeto) en <see cref="ObtenerRequerimientosTecQuery"/> y se manda a
/// <see cref="SubirDocumentoRequerimientoTecCommand"/>, que lo revalida entero en el servidor: el Id no es autoridad.
///
/// <para>
/// El conjunto sigue el camino del alta individual (<c>DrawerGestionDocumento</c>): lectura con reserva del presupuesto de
/// memoria, firma del contenido real, conversión a un único PDF y guardado cifrado. Ante un rechazo solo se intenta borrar
/// el archivo huérfano. Se conserva el PDF si la clave ya está en uso o si algún intento pudo confirmar y el comando
/// no puede comprobarlo. Sin fecha de emisión se rechaza antes de leer o guardar nada: poner la de hoy alargaría la vigencia.
/// Qué documento es lo responde quien lo sube, avisado en la pantalla; <see cref="ResultadoSubidaTec.NoAceptadoPorDatosDeSalud"/> es de B-20.
/// </para>
/// </summary>
public sealed class SubidaDocumentoTenantTecConBackend(
    IMediator mediator,
    IFileStorageService almacenamiento,
    IConversorWordPdfService conversorWord,
    ICombinadorPdfSubida combinador,
    IPresupuestoMemoriaDocumentos presupuesto,
    ILogger<SubidaDocumentoTenantTecConBackend> registro,
    IStringLocalizer<TextosInboundTenantTec> textos)
    : ISubidaDocumentoTenantTec
{
    private const int FactorMemoriaLectura = ArchivoSubidoReservado.FactorMemoriaLectura;

    public bool Disponible => true;

    public async Task<RespuestaSubidaTec> SubirAsync(SolicitudSubidaTec solicitud, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(solicitud);
        if (solicitud.Emision is not { } emision)
            return new RespuestaSubidaTec(ResultadoSubidaTec.Error, Mensaje: textos["SbCheckEmisionFalta"]);

        // Antes de guardar nada: no tener permiso o no poder leer no es que el requerimiento no exista.
        IReadOnlyList<RequerimientoTecDto> filas;
        try
        {
            filas = await mediator.Send(new ObtenerRequerimientosTecQuery(ConVeredictos: false, AvisarSinPermiso: true), ct);
        }
        catch (Exception ex) when (ex is AccesoListadoDenegadoException or ActoExcluidoDelEncargoException)
        {
            return SinPermiso();
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            registro.LogError("No se ha podido comprobar el requerimiento {RequerimientoId} antes de subir. {Diagnostico}",
                solicitud.RequerimientoId, DiagnosticoExcepcion.Describir(ex));
            return new RespuestaSubidaTec(ResultadoSubidaTec.Error, Mensaje: textos["SbLecturaFallida"]);
        }

        var requerimiento = filas.FirstOrDefault(f => f.Id == solicitud.RequerimientoId);
        if (requerimiento is null)
            return new RespuestaSubidaTec(ResultadoSubidaTec.Error, Mensaje: textos["SbRequisitoNoEncontrado"],
                ListaObsoleta: true);

        // La lectura ligera no calcula sustituciones. El comando coteja también el
        // destinatario del original observado, que puede ser más restrictivo.
        if (solicitud.EsperabaAlta && requerimiento.DestinoPropuesto != solicitud.DestinoVisto)
            return new RespuestaSubidaTec(ResultadoSubidaTec.Error,
                Mensaje: textos["SbDestinoCambiado"], ListaObsoleta: true);

        string? archivoUrl;
        try
        {
            string? error, confirmacion;
            (archivoUrl, error, confirmacion) = await GuardarPdfAsync(solicitud, ct);
            if (archivoUrl is null)
                return new RespuestaSubidaTec(ResultadoSubidaTec.Error, Mensaje: error, ConfirmacionUnion: confirmacion);
        }
        catch (PresupuestoMemoriaAgotadoException)
        {
            return new RespuestaSubidaTec(ResultadoSubidaTec.Error, Mensaje: textos["SbServidorOcupado"]);
        }
        catch (ConversionWordPdfOcupadaException)
        {
            return new RespuestaSubidaTec(ResultadoSubidaTec.Error, Mensaje: textos["SbWordOcupado"]);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            registro.LogError("No se ha podido preparar el documento del requerimiento {RequerimientoId}. {Diagnostico}",
                solicitud.RequerimientoId, DiagnosticoExcepcion.Describir(ex));
            return new RespuestaSubidaTec(ResultadoSubidaTec.Error, Mensaje: textos["SbError"]);
        }

        Result<Guid> resultado;
        try
        {
            resultado = await mediator.Send(new SubirDocumentoRequerimientoTecCommand(
                requerimiento.ContratoAccesoId, requerimiento.TipoDocumentoId, requerimiento.Sujeto, requerimiento.SujetoId,
                emision, solicitud.Vencimiento, archivoUrl, solicitud.Comentarios)
            {
                Corregir = solicitud.Original,
                EsperabaAlta = solicitud.EsperabaAlta,
                DestinoVisto = solicitud.DestinoVisto,
                TipoEquivalenteNombre = solicitud.DocumentoQueCubre,
            }, ct);
        }
        catch (ConfirmacionSubidaTecInciertaException excepcion)
        {
            registro.LogWarning(
                "No se ha podido confirmar la subida al requerimiento {RequerimientoId}. Se conserva el PDF. {Diagnostico}",
                solicitud.RequerimientoId, DiagnosticoExcepcion.Describir(excepcion));
            return new RespuestaSubidaTec(ResultadoSubidaTec.Error, Mensaje: ConfirmacionSubidaTecInciertaException.MensajeUsuario,
                ListaObsoleta: true);
        }
        catch (ValidationException validacion)
        {
            // El comando solo deja salir la validación si ningún intento anterior pudo confirmar.
            await DescartarHuerfanoAsync(archivoUrl, solicitud.RequerimientoId);
            return new RespuestaSubidaTec(ResultadoSubidaTec.Error,
                Mensaje: string.Join(" ", validacion.Errors.Select(e => e.ErrorMessage).Distinct()));
        }
        catch (Exception excepcion)
        {
            // Una excepción puede llegar después de que el alta o la renovación confirmara (por ejemplo, al liberar la
            // conexión): borrar dejaría un Documento sin archivo. Como el alta individual, se prefiere el huérfano.
            registro.LogWarning(
                "La subida al requerimiento {RequerimientoId} ha fallado; se conserva el archivo por si un Documento lo adoptó. {Diagnostico}",
                solicitud.RequerimientoId, DiagnosticoExcepcion.Describir(excepcion));
            throw;
        }

        if (resultado.EsFallido)
        {
            if (!resultado.Error.Equals(SubirDocumentoRequerimientoTecErrores.ArchivoYaUtilizado))
                await DescartarHuerfanoAsync(archivoUrl, solicitud.RequerimientoId);
            registro.LogWarning("La subida al requerimiento {RequerimientoId} no se ha guardado: {Codigo}.",
                solicitud.RequerimientoId, resultado.Error.Codigo);
            if (resultado.Error.Equals(SubirDocumentoRequerimientoTecErrores.EmisionDaDocumentoVencido))
                return new RespuestaSubidaTec(ResultadoSubidaTec.Error, Mensaje: textos["SbEmisionDaVencido"], EnFechaEmision: true);
            if (resultado.Error.Equals(SubirDocumentoRequerimientoTecErrores.VencimientoYaPasado))
                return new RespuestaSubidaTec(ResultadoSubidaTec.Error, Mensaje: textos["SbCheckFechaMal"]);
            if (EsDenegacion(resultado.Error))
                return SinPermiso();

            // El motivo del servidor llega a la pantalla (D1 pide un error claro); ninguno identifica a un Gestor CAE (P-4).
            // La lectura previa puede referirse a otro tipo o a una versión anterior del catálogo.
            var nombreTipo = solicitud.DocumentoQueCubre ?? requerimiento.TipoDocumentoNombre;
            string mensaje = resultado.Error.Codigo switch
            {
                "RequerimientoTec.RequisitoEspecifico" => textos["SbDestinoCambiado"],
                "RequerimientoTec.RequisitoNoEncontrado" => textos["SbRequisitoNoEncontrado"],
                "RequerimientoTec.NombrePedidoNoValido" => textos["ReqTipoNombrePedido", nombreTipo],
                "RequerimientoTec.TipoSinCorrespondencia" => textos["SbTipoCambiado", nombreTipo],
                _ => resultado.Error.Mensaje
            };
            return new RespuestaSubidaTec(ResultadoSubidaTec.Error, Mensaje: mensaje,
                ListaObsoleta: resultado.Error.Equals(SubirDocumentoRequerimientoTecErrores.OriginalCambiado)
                    || resultado.Error.Equals(SubirDocumentoRequerimientoTecErrores.RequisitoEspecifico)
                    || resultado.Error.Equals(SubirDocumentoRequerimientoTecErrores.RequisitoNoEncontrado)
                    || resultado.Error.Equals(SubirDocumentoRequerimientoTecErrores.SujetoNoAsignado));
        }

        // El documento ya está guardado: si la segunda lectura falla, la respuesta sigue siendo «Subido», sin siguiente.
        var (siguiente, sinPermiso) = await SiguientePendienteAsync(solicitud.RequerimientoId, requerimiento.ContratoAccesoId, ct);
        return new RespuestaSubidaTec(
            ResultadoSubidaTec.Subido, siguiente?.Id, siguiente is null ? null : $"{siguiente.TipoDocumentoNombre} · {PresentacionTenantTec.ConDocumento(siguiente.SujetoNombre, siguiente.SujetoDocumento)} · {siguiente.CentroNombre}",
            SinPermiso: sinPermiso);
    }

    // «Autorizacion.…» son las denegaciones que da el pipeline antes de ejecutar el comando, o uno de los que este envía.
    private static bool EsDenegacion(Error error) =>
        error.Equals(AutorizacionInboundErrores.SinCapacidad)
        || error.Equals(AutorizacionLecturaAutoridad.SoloAdministrador)
        || error.Equals(ErroresEncargoAdministracion.ActoExcluido)
        || error.Codigo.StartsWith("Autorizacion.", StringComparison.Ordinal);

    private RespuestaSubidaTec SinPermiso() =>
        new(ResultadoSubidaTec.Error, Mensaje: textos["SbSinPermiso"], ListaObsoleta: true, SinPermiso: true);

    /// <summary>
    /// La lista vuelve a leerse para ofrecer el siguiente pendiente, ya sin el que se acaba de subir. Es solo una ayuda para
    /// encadenar: un fallo aquí (también una cancelación) no deshace ni oculta que el documento se guardó. Primero los del
    /// mismo contrato de acceso, para no saltar de Centro mientras quede algo en el que se está. Lee también los veredictos: lo
    /// ya validado sin su original no está pendiente, y solo se ofrece lo que la lista deja subir. Dice también si ya no hay
    /// permiso para leer o si, al fallar la lectura, no se ha podido comprobar.
    /// </summary>
    private async Task<(RequerimientoTecDto? Siguiente, bool SinPermiso)> SiguientePendienteAsync(Guid subidoId, Guid contratoId, CancellationToken ct)
    {
        try
        {
            var filas = await mediator.Send(new ObtenerRequerimientosTecQuery(), ct);
            // Vacía justo después de subir: se pregunta si es por permiso. Sin veredictos, para no anotar como vistas las filas
            // que nadie ha visto (ReferenciasCorreccionTec).
            if (filas.Count == 0)
                await mediator.Send(new ObtenerRequerimientosTecQuery(ConVeredictos: false, AvisarSinPermiso: true), ct);
            return (filas
                // Lo que ya espera validación está entregado, aunque la aceptación anterior siga pidiendo renovarlo.
                .Where(f => f.Id != subidoId && f.AdmiteSubida && f.PendienteDeValidacion is null && f.TipoQueCubreNombre is null
                    && f.Estado is EstadoRequerimientoTecSinVeredicto.PendienteDeSubir
                        or EstadoRequerimientoTecSinVeredicto.RechazadoPorReingreso
                    // Completar un registro con la aceptada en vigor se puede hacer desde la lista, pero no está pendiente.
                    && LaListaDejaSubir(f with { RegistroSinArchivo = null }))
                // Orden estable: dentro y fuera del contrato se respeta el de la lectura.
                .OrderByDescending(f => f.ContratoAccesoId == contratoId)
                .FirstOrDefault(), false);
        }
        catch (Exception excepcion)
        {
            registro.LogWarning(
                "El documento del requerimiento {RequerimientoId} se ha guardado, pero no se ha podido leer el siguiente pendiente. {Diagnostico}",
                subidoId, DiagnosticoExcepcion.Describir(excepcion));
            return (null, true);
        }
    }

    // La entrega solo distingue «Pendiente de validar» de «Guardado», y ninguno de los dos se ofrece.
    private static bool LaListaDejaSubir(RequerimientoTecDto f)
    {
        var situacion = RequerimientosTenantTecConBackend.SituacionDe(f, EstadoEntregaTec.NoDisponible);
        return RequerimientosTenantTecConBackend.PuedeSubir(f, situacion.Estado, situacion.Sustituta);
    }

    /// <summary>
    /// Borra de mejor esfuerzo la clave que ningún Documento adopta. Si falla, registra el Id del requerimiento y el
    /// diagnóstico y conserva la respuesta.
    /// </summary>
    private async Task DescartarHuerfanoAsync(string archivoUrl, Guid requerimientoId)
    {
        try
        {
            await almacenamiento.EliminarAsync(archivoUrl, CancellationToken.None);
        }
        catch (Exception excepcion)
        {
            registro.LogWarning(
                "No se ha podido borrar el archivo huérfano de la subida al requerimiento {RequerimientoId}. {Diagnostico}",
                requerimientoId, DiagnosticoExcepcion.Describir(excepcion));
        }
    }

    private async Task<(string? Clave, string? Error, string? ConfirmacionUnion)> GuardarPdfAsync(
        SolicitudSubidaTec solicitud, CancellationToken ct)
    {
        var (requerimientoId, archivos) = (solicitud.RequerimientoId, solicitud.Archivos);
        if (archivos.Count == 0)
            return (null, textos["SbCheckEspera"], null);
        if (archivos.Count > LimitesUnionPdf.MaximoFicheros)
            return (null, textos["SbCantidad", LimitesUnionPdf.MaximoFicheros], null);

        string Fallo(int indice, string motivo) =>
            textos["SbFalloArchivo", indice + 1, archivos[indice].NombreArchivo, motivo];

        long total = 0;
        for (var i = 0; i < archivos.Count; i++)
        {
            var tamano = archivos[i].Tamano;
            if (tamano <= 0)
                return (null, Fallo(i, textos["SbVacio"]), null);
            if (tamano > LimitesArchivoSubido.TamanoMaximoBytes)
                return (null, Fallo(i, textos["SbCheckTamano", LimitesArchivoSubido.TamanoMaximoMb]), null);
            total += tamano;
            if (total > LimitesUnionPdf.TamanoMaximoTotalBytes)
                return (null, Fallo(i, textos["SbTotal", LimitesUnionPdf.TamanoMaximoTotalMb]), null);
        }

        byte[] pdf;
        // El almacenamiento reserva por su cuenta. Antes de guardar se libera toda la reserva del lote.
        using (var reserva = await presupuesto.ReservarAsync(total * FactorMemoriaLectura, ct))
        {
            var contenidos = new List<(byte[] Contenido, string NombreArchivo)>();
            for (var i = 0; i < archivos.Count; i++)
            {
                var archivo = archivos[i];
                var contenido = new byte[archivo.Tamano];
                try
                {
                    await using var flujo = archivo.Abrir(ct);
                    await flujo.ReadExactlyAsync(contenido, ct);
                    if (await flujo.ReadAsync(new byte[1], ct) > 0)
                        return (null, Fallo(i, textos["SbLongitud"]), null);
                }
                catch (EndOfStreamException)
                {
                    return (null, Fallo(i, textos["SbLongitud"]), null);
                }

                if (!ValidadorFirmaArchivo.EsDocumentoValido(contenido, archivo.NombreArchivo))
                    return (null, Fallo(i, textos["SbFirma"]), null);
                contenidos.Add((contenido, archivo.NombreArchivo));
            }

            using var decodificacion = ConversorArchivosPdf.ReservarDecodificacion(presupuesto, reserva, contenidos);
            int? origen = null;
            try
            {
                var unificado = await ConversorArchivosPdf.UnificarAsync(contenidos, conversorWord, combinador, reserva, decodificacion,
                    indice => origen = indice, exigirPaginas: true, ct);
                pdf = unificado.Contenido;

                // Aquí no se guarda nada entre envíos: la confirmación viaja en la solicitud y solo vale para lo que se avisó.
                if (TextosUnionArchivosSubidos.AvisoDeFirmas([.. contenidos.Select(c => c.NombreArchivo)], unificado.Firmas) is { } aviso)
                {
                    var destino = solicitud.DocumentoQueCubre is { } equivalente
                        ? IdRequerimientoTec.V5(requerimientoId, equivalente) : requerimientoId;
                    var huella = HuellaDeLaUnion(destino, contenidos);
                    if (solicitud.ConfirmacionUnion != huella)
                        return (null, $"{aviso} {TextosUnionArchivosSubidos.Texto(contenidos.Count > 1 ? "SubirOtraVezParaUnir" : "SubirOtraVezParaAdjuntar")}", huella);
                }
            }
            catch (FalloConversionWordPdfException ex) when (origen is int indice
                && ex.Motivo is MotivoFalloConversionWordPdf.Contenido or MotivoFalloConversionWordPdf.TiempoAgotado)
            {
                registro.LogWarning(
                    "Ha fallado la conversión de Word del requerimiento {RequerimientoId}: {Motivo}. {Diagnostico}",
                    requerimientoId, ex.Motivo, DiagnosticoExcepcion.Describir(ex));
                var motivo = ex.Motivo == MotivoFalloConversionWordPdf.TiempoAgotado
                    ? textos["SbWordTiempoAgotado"] : textos["SbNoConvertido"];
                return (null, Fallo(indice, motivo), null);
            }
            catch (PdfConPaginasPerdidasException ex)
            {
                return (null, Fallo(ex.Entrada, textos["SbFaltanPaginas"]), null);
            }
            catch (Exception ex) when (origen is int indice
                && (ex is InvalidDataException || !ConversorArchivosPdf.EsWord(archivos[indice].NombreArchivo))
                && ex is not (OperationCanceledException or OutOfMemoryException or PresupuestoMemoriaAgotadoException))
            {
                return (null, Fallo(indice, textos["SbNoConvertido"]), null);
            }
        }

        using var flujoPdf = new MemoryStream(pdf);
        return (await almacenamiento.GuardarAsync(flujoPdf, "documento.pdf", ct), null, null);
    }

    /// <summary>Identifica lo que se avisó, sea una unión o un solo archivo: el requerimiento y el contenido de cada archivo, en su orden.</summary>
    private static string HuellaDeLaUnion(Guid requerimientoId, IReadOnlyList<(byte[] Contenido, string NombreArchivo)> archivos) =>
        string.Join('|', archivos.Select(a => Convert.ToHexString(SHA256.HashData(a.Contenido))).Prepend(requerimientoId.ToString("N")));
}
