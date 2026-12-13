using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AutorizacionesLectura.Commands.SubirDocumentoRequerimientoTec;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Domain.Common;
using CaeManager.Web.Documentos;
using FluentValidation;
using MediatR;
using ValidadorFirmaArchivoAplicacion = CaeManager.Application.Common.Archivos.ValidadorFirmaArchivo;
using Microsoft.Extensions.Logging;

namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

/// <summary>
/// Subida del Tenant TEC a un requerimiento con datos reales (demo Inbound, P2). La pantalla manda el Id del requerimiento;
/// aquí se busca su clave (contrato de acceso, tipo de documento, sujeto) en <see cref="ObtenerRequerimientosTecQuery"/> y se manda a
/// <see cref="SubirDocumentoRequerimientoTecCommand"/>, que lo revalida entero en el servidor: el Id no es autoridad.
///
/// <para>
/// El archivo sigue el camino del alta individual (<c>DrawerGestionDocumento</c>): lectura con reserva del presupuesto de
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
    IPresupuestoMemoriaDocumentos presupuesto,
    ILogger<SubidaDocumentoTenantTecConBackend> registro)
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

        if (await GuardarPdfAsync(solicitud, ct) is not { } archivoUrl)
            return new RespuestaSubidaTec(ResultadoSubidaTec.Error, Mensaje: ValidadorFirmaArchivoAplicacion.MensajeDocumentoNoValido);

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
                    && f.Estado is EstadoRequerimientoTecSinVeredicto.PendienteDeSubir
                        or EstadoRequerimientoTecSinVeredicto.RechazadoPorReingreso);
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

    /// <summary>Lee, comprueba, convierte y guarda el archivo; null si no es un documento válido.</summary>
    private async Task<string?> GuardarPdfAsync(SolicitudSubidaTec solicitud, CancellationToken ct)
    {
        if (solicitud.Tamano <= 0 || solicitud.Tamano > LimitesArchivoSubido.TamanoMaximoBytes)
            return null;

        byte[] pdf;
        var reserva = await presupuesto.ReservarAsync(solicitud.Tamano * FactorMemoriaLectura, ct);
        try
        {
            var contenido = new byte[solicitud.Tamano];
            await solicitud.Contenido.ReadExactlyAsync(contenido, ct);
            // Un flujo que trae más de lo que declaró no se trunca en silencio: se rechaza.
            if (await solicitud.Contenido.ReadAsync(new byte[1], ct) > 0)
                return null;

            // La extensión la eligió quien sube: se comprueba la firma del contenido real antes de convertir o guardar.
            if (!ValidadorFirmaArchivo.EsDocumentoValido(contenido, solicitud.NombreArchivo))
                return null;

            List<(byte[] Contenido, string NombreArchivo)> contenidos = [(contenido, solicitud.NombreArchivo)];
            using (ConversorArchivosPdf.ReservarDecodificacion(presupuesto, reserva, contenidos))
            {
                pdf = await ConversorArchivosPdf.UnificarAsync(contenidos, conversorWord, ct);
            }
        }
        catch (EndOfStreamException)
        {
            return null;
        }
        finally
        {
            // Antes de guardar: el almacenamiento reserva por su cuenta y esperaría a esta reserva.
            reserva.Dispose();
        }

        using var flujoPdf = new MemoryStream(pdf);
        return await almacenamiento.GuardarAsync(flujoPdf, "documento.pdf", ct);
    }
}
