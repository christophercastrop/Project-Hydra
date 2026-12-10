using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Common;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Requisitos;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.Requisitos.Commands.RetirarEquivalenciaDocumental;

/// <summary>
/// Retira una equivalencia entre documentos (IN-07). No se borra: queda inactiva y deja volver a crear la misma. Retirar
/// una ya retirada no cambia nada.
/// </summary>
[AreaDelEncargo("TiposDocumento")]
public record RetirarEquivalenciaDocumentalCommand(Guid EquivalenciaId, Guid Version = default) : ICommand, IComandoInbound;

public class RetirarEquivalenciaDocumentalCommandValidator : AbstractValidator<RetirarEquivalenciaDocumentalCommand>
{
    public RetirarEquivalenciaDocumentalCommandValidator()
    {
        RuleFor(c => c.EquivalenciaId).NotEmpty();
        RuleFor(c => c.Version).NotEmpty().WithMessage(EquivalenciaDocumentalErrores.MensajeVersionObligatoria);
    }
}

public class RetirarEquivalenciaDocumentalCommandHandler(
    IEquivalenciaDocumentalRepository equivalencias, IPlantillasRequisitosQueryContext plantillas, IAlcanceDatosService alcanceDatos,
    IUnitOfWork unitOfWork, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<RetirarEquivalenciaDocumentalCommand, Result>
{
    public async Task<Result> Handle(RetirarEquivalenciaDocumentalCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        var equivalencia = await equivalencias.ObtenerPorIdAsync(request.EquivalenciaId, cancellationToken);
        if (equivalencia is null)
            return Result.Fallo(EquivalenciaDocumentalErrores.NoEncontrada);

        // El alcance de cartera, el de la plantilla del requisito al que apunta, como al crearla. Con la plantilla o el
        // requisito ya retirados se sigue pudiendo retirar: la equivalencia no cuenta, pero queda limpia.
        var plantilla = await (
            from r in plantillas.RequisitosPlantilla
            join p in plantillas.PlantillasRequisitos on r.PlantillaId equals p.Id
            where r.Id == equivalencia.RequisitoId
            select p).FirstOrDefaultAsync(cancellationToken);
        if (plantilla is null || !await PlantillaRequisitosAutorizacion.PuedeEscribirAsync(plantilla, alcanceDatos, cancellationToken))
            return Result.Fallo(EquivalenciaDocumentalErrores.NoEncontrada);

        // Antes de la versión: retirarla le dio una nueva, y quien la retira otra vez con la que leyó antes ya tiene lo que pedía.
        if (!equivalencia.Activa)
            return Result.Exito();

        if (ConcurrenciaOptimista.Verificar(equivalencia, request.Version, "esta equivalencia entre documentos") is { } conflicto)
            return Result.Fallo(conflicto);

        equivalencia.Retirar();
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Exito();
    }
}

// MUTACION M1b: un comando nuevo de Inbound que olvida el marcador.
public record OlvidaElMarcadorMutacionCommand(Guid Id) : ICommand;
