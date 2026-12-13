using CaeManager.Application.Common;
using CaeManager.Application.HerramientasPdf;
using CaeManager.Application.Inbound.AutorizacionesLectura.Commands.SubirDocumentoRequerimientoTec;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Domain.Common;
using CaeManager.Web.Documentos;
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
/// no puede comprobarlo. Sin emisión se toma hoy, como el alta individual.
/// Todavía no hay filtro de contenido de datos de salud (B-20): nunca responde <see cref="ResultadoSubidaTec.NoAceptadoPorDatosDeSalud"/>.
/// </para>
/// </summary>
public sealed class SubidaDocumentoTenantTecConBackend(
    IMediator mediator,
    IFileStorageService almacenamiento,
    IConversorWordPdfService conversorWord,
    IUnidorPdf unidor,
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

        var requerimiento = (await mediator.Send(new ObtenerRequerimientosTecQuery(ConVeredictos: false), ct))
            .FirstOrDefault(f => f.Id == solicitud.RequerimientoId);
        if (requerimiento is null)
            return new RespuestaSubidaTec(ResultadoSubidaTec.Error, Mensaje: SubirDocumentoRequerimientoTecErrores.RequisitoNoEncontrado.Mensaje);

        string? archivoUrl;
        try
        {
            string? error;
            (archivoUrl, error) = await GuardarPdfAsync(solicitud.Archivos, ct);
            if (archivoUrl is null)
                return new RespuestaSubidaTec(ResultadoSubidaTec.Error, Mensaje: error);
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
                solicitud.Emision ?? DiaDeNegocio.Hoy(), solicitud.Vencimiento, archivoUrl, solicitud.Comentarios), ct);
        }
        catch (ConfirmacionSubidaTecInciertaException excepcion)
        {
            registro.LogWarning(
                "No se ha podido confirmar la subida al requerimiento {RequerimientoId}. Se conserva el PDF. {Diagnostico}",
                solicitud.RequerimientoId, DiagnosticoExcepcion.Describir(excepcion));
            return new RespuestaSubidaTec(ResultadoSubidaTec.Error, Mensaje: ConfirmacionSubidaTecInciertaException.MensajeUsuario);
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
            // El motivo del servidor llega a la pantalla (D1 pide un error claro); ninguno identifica a un Gestor CAE (P-4).
            return new RespuestaSubidaTec(ResultadoSubidaTec.Error, Mensaje: resultado.Error.Mensaje);
        }

        // El documento ya está guardado: si la segunda lectura falla, la respuesta sigue siendo «Subido», sin siguiente.
        var siguiente = await SiguientePendienteAsync(solicitud.RequerimientoId, ct);
        return new RespuestaSubidaTec(
            ResultadoSubidaTec.Subido, siguiente?.Id, siguiente is null ? null : $"{siguiente.TipoDocumentoNombre} · {siguiente.SujetoNombre}");
    }

    /// <summary>
    /// La lista vuelve a leerse para ofrecer el siguiente pendiente, ya sin el que se acaba de subir. Es solo una ayuda para
    /// encadenar: un fallo aquí (también una cancelación) no deshace ni oculta que el documento se guardó.
    /// </summary>
    private async Task<RequerimientoTecDto?> SiguientePendienteAsync(Guid subidoId, CancellationToken ct)
    {
        try
        {
            return (await mediator.Send(new ObtenerRequerimientosTecQuery(ConVeredictos: false), ct))
                .FirstOrDefault(f => f.Id != subidoId && f.AdmiteSubida
                    && f.Estado == EstadoRequerimientoTecSinVeredicto.PendienteDeSubir);
        }
        catch (Exception excepcion)
        {
            registro.LogWarning(
                "El documento del requerimiento {RequerimientoId} se ha guardado, pero no se ha podido leer el siguiente pendiente. {Diagnostico}",
                subidoId, DiagnosticoExcepcion.Describir(excepcion));
            return null;
        }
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

    private string MotivoPdf(string codigo) => codigo switch
    {
        ErroresUnirPdf.DemasiadasPaginas or ErroresUnirPdf.TotalDemasiadasPaginas =>
            textos["SbPaginas", LimitesUnionPdf.MaximoPaginasTotales],
        ErroresUnirPdf.DemasiadoComplejo => textos["SbComplejo"],
        ErroresUnirPdf.DemasiadoGrande => textos["SbTotal", LimitesUnionPdf.TamanoMaximoTotalMb],
        ErroresUnirPdf.Ilegible or ErroresUnirPdf.ConContrasena or ErroresUnirPdf.NoEsPdf => textos["SbNoConvertido"],
        _ => throw new InvalidOperationException()
    };

    private async Task<(string? Clave, string? Error)> GuardarPdfAsync(IReadOnlyList<ArchivoSubidaTec> archivos, CancellationToken ct)
    {
        if (archivos.Count == 0)
            return (null, textos["SbCheckEspera"]);
        if (archivos.Count > LimitesUnionPdf.MaximoFicheros)
            return (null, textos["SbCantidad", LimitesUnionPdf.MaximoFicheros]);

        string Fallo(int indice, string motivo) =>
            textos["SbFalloArchivo", indice + 1, archivos[indice].NombreArchivo, motivo];

        long total = 0;
        for (var i = 0; i < archivos.Count; i++)
        {
            var tamano = archivos[i].Tamano;
            if (tamano <= 0)
                return (null, Fallo(i, textos["SbVacio"]));
            if (tamano > LimitesArchivoSubido.TamanoMaximoBytes)
                return (null, Fallo(i, textos["SbCheckTamano", LimitesArchivoSubido.TamanoMaximoMb]));
            total += tamano;
            if (total > LimitesUnionPdf.TamanoMaximoTotalBytes)
                return (null, Fallo(i, textos["SbTotal", LimitesUnionPdf.TamanoMaximoTotalMb]));
        }

        byte[] pdf;
        // Se usa el mismo factor de lectura que en el alta individual de Outbound.
        // El almacenamiento reserva por su cuenta. Antes de guardar se libera toda la reserva del lote.
        ReservaMemoriaDocumentos? reserva = await presupuesto.ReservarAsync(total * FactorMemoriaLectura, ct);
        try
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
                        return (null, Fallo(i, textos["SbLongitud"]));
                }
                catch (EndOfStreamException)
                {
                    return (null, Fallo(i, textos["SbLongitud"]));
                }

                if (!ValidadorFirmaArchivo.EsDocumentoValido(contenido, archivo.NombreArchivo))
                    return (null, Fallo(i, textos["SbFirma"]));
                contenidos.Add((contenido, archivo.NombreArchivo));
            }

            using var decodificacion = ConversorArchivosPdf.ReservarDecodificacion(presupuesto, reserva, contenidos);
            var pdfs = new List<byte[]>(contenidos.Count);
            var paginas = 0;
            long totalPdf = 0;
            for (var i = 0; i < contenidos.Count; i++)
            {
                var (contenido, nombre) = contenidos[i];
                if (ConversorArchivosPdf.EsWord(nombre))
                    contenido = await conversorWord.ConvertirAPdfAsync(contenido, ct);
                else if (ConversorArchivosPdf.EsImagen(nombre))
                {
                    try
                    {
                        contenido = await ConversorArchivosPdf.UnificarAsync([contenidos[i]], conversorWord, ct);
                    }
                    catch (InvalidDataException)
                    {
                        return (null, Fallo(i, textos["SbNoConvertido"]));
                    }
                }

                // Una conversión puede hacer que el lote ya no quepa en la petición al proceso aparte.
                totalPdf += contenido.Length;
                if (totalPdf > LimitesUnionPdf.TamanoMaximoTotalBytes)
                    return (null, textos["SbTotal", LimitesUnionPdf.TamanoMaximoTotalMb]);

                // Tanto la inspección como la unión de PDF ajenos se hacen en el proceso aparte.
                var info = await unidor.InspeccionarAsync(contenido, ct);
                if (info.EsFallido)
                    return (null, Fallo(i, MotivoPdf(info.Error.Codigo)));
                if (info.Valor.NumeroPaginas <= 0)
                    return (null, Fallo(i, textos["SbNoConvertido"]));
                paginas += info.Valor.NumeroPaginas;
                if (paginas > LimitesUnionPdf.MaximoPaginasTotales)
                    return (null, textos["SbPaginas", LimitesUnionPdf.MaximoPaginasTotales]);
                pdfs.Add(contenido);
            }

            var unido = await unidor.UnirAsync(pdfs, ct);
            if (unido.EsFallido)
                return (null, MotivoPdf(unido.Error.Codigo));
            pdf = unido.Valor.Contenido;
        }
        catch (EntradaPdfRetenidaException)
        {
            // El proceso puede seguir usando los bytes del lote.
            EntradaPdfRetenidaException.Retener(reserva);
            reserva = null;
            throw;
        }
        finally
        {
            reserva?.Dispose();
        }

        using var flujoPdf = new MemoryStream(pdf);
        return (await almacenamiento.GuardarAsync(flujoPdf, "documento.pdf", ct), null);
    }
}
