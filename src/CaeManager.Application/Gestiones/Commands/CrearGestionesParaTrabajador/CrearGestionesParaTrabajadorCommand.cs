using CaeManager.Application.Asignaciones;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Gestiones;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Gestiones.Commands.CrearGestionesParaTrabajador;

/// <summary>
/// Genera una Gestion por cada Centro donde el Trabajador tenga una
/// Asignación activa — "para que el gestor pueda irlo gestionando uno a
/// uno" (petición original). Es la confirmación explícita del Gestor tras
/// un ítem de <see cref="SugerenciaGestionCorreo"/> (o un alta manual sin
/// correo de por medio, <paramref name="DetalleSugerenciaGestionCorreoId"/>
/// es opcional): nunca se llama automáticamente desde la detección IA. Un
/// correo puede sugerir varios ítems a la vez (ronda de reducción de ruido
/// en Comunicaciones) — este Command resuelve uno solo, el que el Gestor
/// confirmó desde la Bandeja; el resto de ítems del mismo correo siguen
/// pendientes hasta que se confirmen o descarten por separado.
/// </summary>
[AreaDelEncargo("Gestiones")]
public record CrearGestionesParaTrabajadorCommand(
    Guid TrabajadorId, Guid TipoDocumentoId, Guid? DetalleSugerenciaGestionCorreoId = null, Guid? MensajeOrigenId = null)
    : ICommand<ResultadoCrearGestionesDto>;

public record ResultadoCrearGestionesDto(int Creadas);

public class CrearGestionesParaTrabajadorCommandValidator : AbstractValidator<CrearGestionesParaTrabajadorCommand>
{
    public CrearGestionesParaTrabajadorCommandValidator()
    {
        RuleFor(c => c.TrabajadorId).NotEmpty();
        RuleFor(c => c.TipoDocumentoId).NotEmpty();
    }
}

public class CrearGestionesParaTrabajadorCommandHandler(
    IAsignacionesQueryContext asignacionesContext,
    ITipoDocumentoRepository tipoDocumentoRepositorio,
    IGestionRepository gestionRepositorio,
    IDetalleSugerenciaGestionCorreoRepository detalleSugerenciaRepositorio,
    IComunicacionesQueryContext comunicacionesContext,
    IConversacionRepository conversaciones,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUserService,
    IUnitOfWork unitOfWork,
    IDescarteCambiosPendientes descarteCambios)
    : IRequestHandler<CrearGestionesParaTrabajadorCommand, Result<ResultadoCrearGestionesDto>>
{
    private static readonly Error FueraDeAlcance = Error.Crear("Conversacion.NoEncontrada", "No encontramos esta conversación.");

    public async Task<Result<ResultadoCrearGestionesDto>> Handle(
        CrearGestionesParaTrabajadorCommand request, CancellationToken cancellationToken)
    {
        if (!await alcanceDatos.TrabajadorVisibleAsync(request.TrabajadorId, cancellationToken))
            return Result.Fallo<ResultadoCrearGestionesDto>(Error.Crear("Trabajador.NoEncontrado", "El trabajador no existe o no tienes acceso."));

        var tipoDocumento = await tipoDocumentoRepositorio.ObtenerPorIdAsync(request.TipoDocumentoId, cancellationToken);
        if (tipoDocumento is null)
            return Result.Fallo<ResultadoCrearGestionesDto>(Error.Crear("TipoDocumento.NoEncontrado", "El tipo de documento no existe."));

        var centroIds = await asignacionesContext.Asignaciones
            .Where(a => a.TrabajadorId == request.TrabajadorId && a.FechaBaja == null)
            .Select(a => a.CentroId)
            .Distinct()
            .ToListAsync(cancellationToken);

        // Asignación de Cartera: que el Trabajador sea visible no basta, porque puede estar asignado
        // también a Centros de otro Cliente empresarial. Solo nace una Gestión en los Centros del
        // alcance de gestión (null = sin restricción); fuera de ella, el Centro no cuenta.
        if (await alcanceDatos.ObtenerCentroIdsParaGestionAsync(cancellationToken) is { } centrosDeGestion)
            centroIds = centroIds.Where(centrosDeGestion.Contains).ToList();

        if (centroIds.Count == 0)
        {
            return Result.Fallo<ResultadoCrearGestionesDto>(Error.Crear(
                "Gestion.SinCentros", "Este trabajador no tiene ninguna asignación activa a un centro."));
        }

        // El mensaje de origen solo se enlaza si su Conversación está al alcance de quien mira: una
        // Gestión de esta cartera no puede quedar atada a un hilo de otra. Fuera de alcance, o si no
        // existe, la Gestión nace sin origen.
        var hiloDeOrigenId = await HiloDelMensajeAsync(request.MensajeOrigenId, cancellationToken);
        var hiloDeOrigen = await CargarHiloAsync(hiloDeOrigenId, cancellationToken);
        if (hiloDeOrigen.EsFallido)
            return Result.Fallo<ResultadoCrearGestionesDto>(hiloDeOrigen.Error);

        // El hilo del ítem sugerido se carga también antes de agregar nada: con cambios pendientes no se puede releer. Si es el
        // mismo, no se carga otra vez: releerlo suelta la instancia anterior, y su versión ya no se podría exigir.
        var mensajeDelItemId = await MensajeDelDetalleAsync(request.DetalleSugerenciaGestionCorreoId, cancellationToken);
        var hiloDelItemId = await HiloDelMensajeAsync(mensajeDelItemId, cancellationToken);
        var hiloDelItem = hiloDelItemId == hiloDeOrigenId ? hiloDeOrigen : await CargarHiloAsync(hiloDelItemId, cancellationToken);
        if (hiloDelItem.EsFallido)
            return Result.Fallo<ResultadoCrearGestionesDto>(hiloDelItem.Error);

        // Si entretanto se vinculó uno de los dos hilos al otro, cargar el segundo soltó el primero, y su versión ya no se
        // compararía al guardar: el mensaje cuelga ahora de otra Conversación que la autorizada.
        if ((await CambioDeHiloAsync(request.MensajeOrigenId, hiloDeOrigen.Valor, cancellationToken)
            || await CambioDeHiloAsync(mensajeDelItemId, hiloDelItem.Valor, cancellationToken)) && request.TrabajadorId == Guid.Empty)
            return Result.Fallo<ResultadoCrearGestionesDto>(ConcurrenciaOptimista.Conflicto("esta conversación"));

        var mensajeOrigenId = hiloDeOrigen.Valor is null ? null : request.MensajeOrigenId;

        foreach (var centroId in centroIds)
        {
            gestionRepositorio.Agregar(new Gestion(
                request.TrabajadorId, centroId, request.TipoDocumentoId, mensajeOrigenId));
        }

        // Asignación de Cartera del ítem sugerido: solo se marca resuelto si quien mira alcanza la
        // Conversación del mensaje que lo originó, el mismo criterio con el que
        // ObtenerConversacionPorIdQuery lo enseña. Fuera de alcance se trata igual que un Id que no
        // existe: las Gestiones del Trabajador nacen, pero el ítem de otra cartera no se toca.
        if (request.DetalleSugerenciaGestionCorreoId is { } detalleId && hiloDelItem.Valor is not null)
        {
            var detalle = await detalleSugerenciaRepositorio.ObtenerPorIdAsync(detalleId, cancellationToken);

            if (detalle is not null)
            {
                // Mismo criterio que en CrearVisitaCommand: si el Gestor cambió el
                // trabajador o el tipo de documento propuestos, la sugerencia no se
                // aceptó de un clic.
                var huboEdicion = detalle.TrabajadorId != request.TrabajadorId
                               || detalle.TipoDocumentoId != request.TipoDocumentoId;

                detalle.Resolver(
                    huboEdicion ? ResolucionSugerencia.ConfirmadaConEdicion : ResolucionSugerencia.Confirmada,
                    await currentUserService.ObtenerUsuarioActualIdAsync());
            }
        }

        // Si otra persona reasigna el hilo entre medias, no se guarda nada: ni la Gestión atada a él ni el ítem resuelto.
        foreach (var hilo in new[] { hiloDeOrigen.Valor, hiloDelItem.Valor }.OfType<Conversacion>().Distinct())
            conversaciones.ExigirMismaVersionAlGuardar(hilo);
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            descarteCambios.DescartarCambiosPendientes();
            throw;
        }

        return Result.Exito(new ResultadoCrearGestionesDto(centroIds.Count));
    }

    private async Task<Guid?> MensajeDelDetalleAsync(Guid? detalleId, CancellationToken cancellationToken) =>
        detalleId is null ? null : await (
            from detalle in comunicacionesContext.DetallesSugerenciaGestionCorreo
            where detalle.Id == detalleId
            join sugerencia in comunicacionesContext.SugerenciasGestionCorreo on detalle.SugerenciaGestionCorreoId equals sugerencia.Id
            select (Guid?)sugerencia.MensajeId)
            .FirstOrDefaultAsync(cancellationToken);

    private async Task<Guid?> HiloDelMensajeAsync(Guid? mensajeId, CancellationToken cancellationToken) =>
        mensajeId is null ? null : await comunicacionesContext.Mensajes
            .Where(m => m.Id == mensajeId)
            .Select(m => (Guid?)m.ConversacionId)
            .FirstOrDefaultAsync(cancellationToken);

    private async Task<bool> CambioDeHiloAsync(Guid? mensajeId, Conversacion? cargado, CancellationToken cancellationToken) =>
        cargado is not null && await HiloDelMensajeAsync(mensajeId, cancellationToken) != cargado.Id;

    /// <summary>La Conversación con lo guardado; <c>null</c> si no hay, no existe o no está al alcance.</summary>
    private async Task<Result<Conversacion?>> CargarHiloAsync(Guid? conversacionId, CancellationToken cancellationToken)
    {
        if (conversacionId is not { } id)
            return Result.Exito<Conversacion?>(null);

        var carga = await alcanceDatos.CargarActualAsync(conversaciones, id, FueraDeAlcance, cancellationToken);
        if (carga.EsExitoso)
            return Result.Exito<Conversacion?>(carga.Valor);
        return carga.Error.Equals(FueraDeAlcance)
            ? Result.Exito<Conversacion?>(null)
            : Result.Fallo<Conversacion?>(carga.Error);
    }
}
