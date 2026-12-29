using System.IO.Compression;
using CaeManager.Application.Visitas.Queries.ObtenerPaqueteDocumentalVisita;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Visitas.Commands.MarcarDocumentacionGestionada;
using CaeManager.Domain.Centros;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Comunicaciones.Commands.EnviarMensajeNuevo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Visitas;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Visitas.Commands.EnviarPaqueteAcreditacionVisita;

/// <summary>
/// Envía por correo el paquete de acreditación de una Visita y la deja con la documentación
/// gestionada (decisión del propietario, 2026-10-09): es la primera de las dos salidas de
/// «Por gestionar»; la otra es <c>MarcarDocumentacionGestionadaCommand</c>.
/// <para>
/// El envío en sí es el de <see cref="EnviarMensajeNuevoCommand"/>, con todas sus reglas de
/// buzón y de alcance. Lo que este comando añade es la Visita: se comprueba ANTES de enviar
/// que quien envía tiene alcance de gestión sobre su Centro, que no está cancelada y que no
/// cambió desde que se preparó el paquete (<paramref name="VersionVisita"/>). Si cambió, no
/// se envía: el adjunto se construyó para quienes entraban entonces, y saldría sin el
/// Trabajador que se acaba de añadir.
/// </para>
/// <para>
/// El adjunto llega de la pantalla, que lo obtuvo de <c>ObtenerPaqueteDocumentalVisitaQuery</c>
/// (la que autoriza la entrega y registra el acceso a documentos sensibles). Si cambia el día
/// de negocio se repite esa consulta y solo sale el paquete si sigue siendo el que se revisó.
/// </para>
/// </summary>
[AreaDelEncargo("Visitas")]
public record EnviarPaqueteAcreditacionVisitaCommand(
    Guid VisitaId, Guid VersionVisita, Guid ConexionIntegracionId, IReadOnlyList<string> Destinatarios,
    string Asunto, string CuerpoHtml, IReadOnlyList<AdjuntoParaEnviarDto> Adjuntos) : ICommand<Guid>
{
    // Los dos compositores conservan el día de la consulta aunque se envíe mucho después.
    public DateOnly DiaPreparacion { get; init; } = DiaDeNegocio.Hoy();
}

public class EnviarPaqueteAcreditacionVisitaCommandValidator : AbstractValidator<EnviarPaqueteAcreditacionVisitaCommand>
{
    public EnviarPaqueteAcreditacionVisitaCommandValidator()
    {
        RuleFor(c => c.VisitaId).NotEmpty();
        // Aquí la versión no es opcional: «sin versión» apagaría la única garantía del comando,
        // que el paquete no salga si la Visita cambió desde que se preparó.
        RuleFor(c => c.VersionVisita).NotEmpty();
        RuleFor(c => c.Adjuntos).NotEmpty().WithMessage("El envío del paquete de acreditación debe llevar el paquete adjunto.");
    }
}

public class EnviarPaqueteAcreditacionVisitaCommandHandler(
    IVisitaRepository repositorio, ICentrosQueryContext centrosContext, IAlcanceDatosService alcanceDatos,
    ISender mediator, IUnitOfWork unitOfWork,
    ILogger<EnviarPaqueteAcreditacionVisitaCommandHandler> logger,
    IDescarteCambiosPendientes descarteCambios)
    : IRequestHandler<EnviarPaqueteAcreditacionVisitaCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(EnviarPaqueteAcreditacionVisitaCommand request, CancellationToken cancellationToken)
    {
        // La Visita es una coordenada que llega del cliente, no autoridad: sin alcance de
        // gestión sobre su Centro no hay ni envío ni marca, y se responde como inexistente.
        // Se lee de la base y no de la copia que ya tenga el circuito: el correo no se puede retirar.
        var visita = await repositorio.ObtenerPorIdActualizadoAsync(request.VisitaId, cancellationToken);
        if (visita is null || !await AutorizacionCancelacionVisita.PuedeGestionarAsync(alcanceDatos, visita, cancellationToken))
            return Result.Fallo<Guid>(AutorizacionCancelacionVisita.NoEncontrada);

        // FS-11: una Visita cancelada no se modifica; primero se reactiva.
        if (visita.EstaCancelada)
            return Result.Fallo<Guid>(Error.Crear("Visita.Cancelada", "Esta visita está cancelada. Reactívala antes de modificarla."));

        if (ConcurrenciaOptimista.Verificar(visita, request.VersionVisita, "esta visita") is { } conflicto)
            return Result.Fallo<Guid>(conflicto);

        // P1-X2, la misma regla que la marca manual: un Centro sin gestión CAE no tiene
        // paquete de acreditación ni documentación que dar por gestionada.
        var centro = await centrosContext.Centros
            .Where(c => c.Id == visita.CentroId)
            .ConIdDeClienteEmpresarial()
            .Select(c => new { c.Centro.GestionCae, c.ClienteEmpresarialId })
            .FirstOrDefaultAsync(cancellationToken);
        if (centro is null || centro.GestionCae == ModalidadGestionCae.SinGestionCae)
            return Result.Fallo<Guid>(MarcarDocumentacionGestionadaCommandHandler.CentroSinGestionCae);

        if (request.DiaPreparacion != DiaDeNegocio.Hoy())
        {
            var actual = await mediator.Send(new ObtenerPaqueteDocumentalVisitaQuery(request.VisitaId), cancellationToken);
            if (actual.EsFallido)
                return Result.Fallo<Guid>(actual.Error);
            if (actual.Valor.DiaPreparacion != DiaDeNegocio.Hoy()
                || request.Adjuntos is not [var adjunto] || !MismoPaquete(adjunto, actual.Valor, cancellationToken))
                return Result.Fallo<Guid>(Error.Crear("Visita.PaqueteCambiado",
                    "El paquete ha cambiado. Cierra el envío y vuelve a preparar el paquete para revisarlo."));

            // El armado puede tardar. No enviar si mientras tanto cambió la Visita.
            var releida = await repositorio.ObtenerPorIdActualizadoAsync(request.VisitaId, cancellationToken);
            if (releida is null || !await AutorizacionCancelacionVisita.PuedeGestionarAsync(alcanceDatos, releida, cancellationToken))
                return Result.Fallo<Guid>(AutorizacionCancelacionVisita.NoEncontrada);
            if (ConcurrenciaOptimista.Verificar(releida, request.VersionVisita, "esta visita") is { } cambio)
                return Result.Fallo<Guid>(cambio);
        }

        var envio = await mediator.Send(
            new EnviarMensajeNuevoCommand(
                request.ConexionIntegracionId, request.Destinatarios, request.Asunto, request.CuerpoHtml,
                centro.ClienteEmpresarialId, Adjuntos: request.Adjuntos,
                Origen: OrigenSalidaComunicacion.PaqueteAcreditacion),
            cancellationToken);
        if (envio.EsFallido)
            return envio;

        // El correo ya salió. Si la marca no entra (alguien
        // tocó la Visita en este instante, o la base falla al guardar), el envío no se da por
        // fallido: responder con error invitaría a reenviar el mismo paquete. La Visita se queda
        // «Por gestionar», que es el lado seguro, y se puede marcar a mano. Por lo mismo el
        // guardado no atiende a la cancelación de la petición: el correo ya no se puede retirar.
        try
        {
            // Registrar el correo puede haber soltado lo que el circuito tenía cargado: la marca en la Visita de antes no se
            // guardaría. La releída solo se marca si sigue siendo la que se preparó.
            var actual = await repositorio.ObtenerPorIdAsync(visita.Id, CancellationToken.None);
            if (actual is null || ConcurrenciaOptimista.Verificar(actual, request.VersionVisita, "esta visita") is not null)
            {
                logger.LogWarning(
                    "El paquete de la visita {VisitaId} se envió, pero no se marcó su documentación como gestionada: la visita cambió entre medias.",
                    visita.Id);
                return envio;
            }

            actual.MarcarDocumentacionGestionada(DateTime.UtcNow);
            await unitOfWork.SaveChangesAsync(CancellationToken.None);
        }
#pragma warning disable CA1031 // El correo ya salió: ningún fallo de la marca puede llegar a quien lo envió.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            logger.LogWarning(
                "El paquete de la visita {VisitaId} se envió, pero no se pudo marcar su documentación como gestionada. {Diagnostico}",
                visita.Id, DiagnosticoExcepcion.Describir(ex));
            descarteCambios.DescartarTrasEnviar(logger);
        }

        return envio;
    }

    // La hora de cada entrada del ZIP cambia al reconstruirlo. Se comparan los archivos
    // con memoria acotada y sin exigir el mismo orden de selección.
    private static bool MismoPaquete(AdjuntoParaEnviarDto adjunto, PaqueteDocumentalDescargaDto actual, CancellationToken ct)
    {
        if (adjunto.NombreArchivo != actual.NombreArchivo) return false;
        try
        {
            using var anterior = new ZipArchive(new MemoryStream(adjunto.Contenido), ZipArchiveMode.Read);
            using var nuevo = new ZipArchive(new MemoryStream(actual.Contenido), ZipArchiveMode.Read);
            if (anterior.Entries.Count != nuevo.Entries.Count) return false;

            var a = new byte[8192];
            var b = new byte[a.Length];
            foreach (var entrada in nuevo.Entries)
            {
                if (anterior.GetEntry(entrada.FullName) is not { } previa || previa.Length != entrada.Length)
                    return false;
                using var origen = previa.Open();
                using var destino = entrada.Open();
                int leidos;
                do
                {
                    ct.ThrowIfCancellationRequested();
                    leidos = destino.ReadAtLeast(b, b.Length, throwOnEndOfStream: false);
                    if (origen.ReadAtLeast(a, a.Length, throwOnEndOfStream: false) != leidos
                        || !a.AsSpan(0, leidos).SequenceEqual(b.AsSpan(0, leidos)))
                        return false;
                } while (leidos > 0);
            }
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }
}
