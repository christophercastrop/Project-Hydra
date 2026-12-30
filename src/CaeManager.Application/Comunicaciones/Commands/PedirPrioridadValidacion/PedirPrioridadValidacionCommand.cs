using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Commands.EnviarMensajeNuevo;
using CaeManager.Application.Comunicaciones.Queries.ObtenerBorradorPedirPrioridad;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Integraciones;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Comunicaciones.Commands.PedirPrioridadValidacion;

/// <summary>
/// Fase G: envía el borrador construido por
/// <see cref="Queries.ObtenerBorradorPedirPrioridad.ObtenerBorradorPedirPrioridadQuery"/>
/// (ya editado por el Gestor) y deja rastro en
/// <see cref="SolicitudPrioridadDocumento"/>. La conexión de correo se
/// resuelve aquí, en el servidor — nunca se confía en un
/// <c>ConexionIntegracionId</c> que llegara del cliente — con la misma
/// lógica que ya usó la Query para sugerir el borrador.
/// </summary>
[AreaDelEncargo("Comunicaciones")]
public record PedirPrioridadValidacionCommand(
    Guid CentroId, IReadOnlyList<string> Destinatarios, string Asunto, string CuerpoHtml) : ICommand
{
    public IReadOnlyList<Guid>? AcreditacionesConfirmadas { get; init; }
}

public class PedirPrioridadValidacionCommandValidator : AbstractValidator<PedirPrioridadValidacionCommand>
{
    public PedirPrioridadValidacionCommandValidator()
    {
        RuleFor(c => c.CentroId).NotEmpty();
        RuleFor(c => c.Destinatarios).NotEmpty().WithMessage("Indica al menos un destinatario.");
        RuleForEach(c => c.Destinatarios).EmailAddress().WithMessage("Alguno de los destinatarios no es un correo válido.");
        RuleFor(c => c.Asunto).NotEmpty().WithMessage("El asunto es obligatorio.").MaximumLength(Conversacion.LongitudMaximaAsunto);
        RuleFor(c => c.CuerpoHtml).NotEmpty().WithMessage("El mensaje no puede estar vacío.");
    }
}

public class PedirPrioridadValidacionCommandHandler(
    ICentrosQueryContext centrosContext,
    IIntegracionesQueryContext integracionesContext,
    ISolicitudPrioridadDocumentoRepository solicitudRepositorio,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUserService,
    IMediator mediator,
    IUnitOfWork unitOfWork,
    IDescarteCambiosPendientes descarteCambios,
    ILogger<PedirPrioridadValidacionCommandHandler> logger)
    : IRequestHandler<PedirPrioridadValidacionCommand, Result>
{
    public async Task<Result> Handle(PedirPrioridadValidacionCommand request, CancellationToken cancellationToken)
    {
        var centro = await centrosContext.Centros.FirstOrDefaultAsync(c => c.Id == request.CentroId, cancellationToken);
        if (centro is null || !await alcanceDatos.CentroVisibleAsync(centro.Id, cancellationToken))
            return Result.Fallo(Error.Crear("Centro.NoEncontrado", "No encontramos este centro."));

        var usuarioId = await currentUserService.ObtenerUsuarioActualIdAsync();
        if (usuarioId is null)
            return Result.Fallo(Error.Crear("SolicitudPrioridad.SinUsuario", "No pudimos identificar quién envía esta solicitud."));

        // GestorPropietarioId != null excluido a propósito — ver el mismo
        // comentario en EnviarReclamacionCommand: un buzón personal también
        // tiene ClienteId null, y sin este filtro "pedir prioridad" podía
        // salir desde el buzón personal de un gestor cualquiera.
        var conexionId = await integracionesContext.ConexionesIntegracion
            .Where(c => c.Proveedor == ProveedorIntegracion.Microsoft365 && c.Estado == EstadoConexionIntegracion.Habilitada)
            .Where(c => c.GestorPropietarioId == null)
            .Where(c => c.ClienteId == null || c.ClienteId == centro.ClienteId)
            .OrderByDescending(c => c.ClienteId != null)
            // Dentro de cada grupo, una verificada antes que una sin verificar: un buzón general antiguo que ha perdido la verificación no tapa a otro verificado.
            .ThenByDescending(CaeManager.Application.Integraciones.ConsultasConexionIntegracion.VerificadaVigente(DateTime.UtcNow))
            // Varios buzones generales (los compartidos del Tenant): el conectado primero, para que la elección no dependa del orden de la base de datos.
            .ThenBy(c => c.FechaConectadaUtc)
            .ThenBy(c => c.Id)
            .Select(c => (Guid?)c.Id)
            .FirstOrDefaultAsync(cancellationToken);

        if (conexionId is null)
            return Result.Fallo(Error.Crear(
                "SolicitudPrioridad.SinBuzonConectado", "No hay ningún buzón de correo conectado — conecta uno de Microsoft 365 antes de enviar."));

        if (request.AcreditacionesConfirmadas is { } confirmadas)
        {
            var actual = await mediator.Send(new ObtenerBorradorPedirPrioridadQuery(centro.Id), cancellationToken);
            if (actual.EsFallido) return Result.Fallo(actual.Error);
            if (confirmadas.Count == 0 || !confirmadas.ToHashSet().SetEquals(actual.Valor.AcreditacionesSubidas))
                return Result.Fallo(Error.Crear("SolicitudPrioridad.Desactualizada",
                    "Han cambiado las acreditaciones pendientes. Vuelve a abrir la solicitud y revisa el mensaje."));
        }

        var envioResultado = await mediator.Send(
            new EnviarMensajeNuevoCommand(
                conexionId.Value, request.Destinatarios, request.Asunto, request.CuerpoHtml, centro.ClienteId,
                Origen: OrigenSalidaComunicacion.PrioridadValidacion)
            {
                CentroPrioridadId = centro.Id,
            },
            cancellationToken);
        if (envioResultado.EsFallido)
            return Result.Fallo(envioResultado.Error);

        // El correo ya salió: ni la cancelación ni un fallo al anotar la solicitud se devuelven como error, que invitaría a
        // enviarlo otra vez.
        try
        {
            solicitudRepositorio.Agregar(new SolicitudPrioridadDocumento(centro.Id, usuarioId.Value, DateTime.UtcNow));
            await unitOfWork.SaveChangesAsync(CancellationToken.None);
        }
#pragma warning disable CA1031 // El correo ya salió: ningún fallo posterior puede llegar a quien lo envió.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            logger.LogError(
                "La petición de prioridad del Centro {CentroId} se envió, pero no se pudo anotar la solicitud. Requiere reconciliación manual. {Diagnostico}",
                request.CentroId, DiagnosticoExcepcion.Describir(ex));
            descarteCambios.DescartarTrasEnviar(logger);
        }

        return Result.Exito();
    }
}
