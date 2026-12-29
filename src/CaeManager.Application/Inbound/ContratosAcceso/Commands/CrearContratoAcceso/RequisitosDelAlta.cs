using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerRequisitosNoAplicaContrato;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Inbound.Requisitos.Commands.AjustesContrato;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Commands.CrearContratoAcceso;

/// <summary>Un documento que se deja de exigir solo en el contrato que se da de alta: motivo y quién lo autoriza.</summary>
public sealed record RequisitoNoExigidoEnElAlta(
    Guid TipoDocumentoId, string Motivo, string AutorizadoPorNombre, DateOnly? VigenteHasta = null);

/// <summary>Si la falta de un documento impide el acceso, solo en el contrato que se da de alta.</summary>
public sealed record ObligatoriedadEnElAlta(Guid TipoDocumentoId, bool Obligatorio);

/// <summary>Un documento que se pide además, solo en el contrato que se da de alta.</summary>
public sealed record RequisitoAnadidoEnElAlta(Guid TipoDocumentoId, bool Obligatorio);

/// <summary>
/// Los cambios del paso «Requisitos y control» del alta (Chris, 2026-12-24). Valen solo para el contrato que se crea y se
/// guardan con él, en la misma transacción: si uno se rechaza, no hay contrato. Vacío, el contrato pide lo configurado. Van por
/// tipo de documento, que es lo que se ve en pantalla; el servidor los lleva a todos los requisitos que lo piden.
/// </summary>
public sealed record RequisitosDelAlta
{
    public const int Maximo = 100;

    public IReadOnlyList<RequisitoNoExigidoEnElAlta> NoExigidos { get; init; } = [];
    public IReadOnlyList<ObligatoriedadEnElAlta> Cambiados { get; init; } = [];
    public IReadOnlyList<RequisitoAnadidoEnElAlta> Anadidos { get; init; } = [];

    internal bool Vacio => NoExigidos.Count == 0 && Cambiados.Count == 0 && Anadidos.Count == 0;

    // Un tipo de documento lleva un solo cambio: dejar de exigirlo y hacerlo obligatorio a la vez no tiene lectura.
    internal bool Coherente
    {
        get
        {
            var tipos = NoExigidos.Select(r => r.TipoDocumentoId).Concat(Cambiados.Select(r => r.TipoDocumentoId))
                .Concat(Anadidos.Select(r => r.TipoDocumentoId)).ToList();
            return tipos.Count <= Maximo && !tipos.Contains(Guid.Empty) && tipos.Distinct().Count() == tipos.Count;
        }
    }
}

public sealed class RequisitosDelAltaValidator : AbstractValidator<RequisitosDelAlta>
{
    public RequisitosDelAltaValidator()
    {
        RuleFor(r => r).Must(r => r.Coherente).WithMessage(AplicadorRequisitosDelAlta.SeleccionInvalida.Mensaje);
        RuleForEach(r => r.NoExigidos).ChildRules(r =>
        {
            r.RuleFor(x => x.Motivo).NotEmpty().WithMessage("Escribe el motivo por el que no se exige.")
                .MaximumLength(ExcepcionRequisito.LongitudMaximaMotivo);
            r.RuleFor(x => x.AutorizadoPorNombre).NotEmpty().WithMessage("Indica quién lo autoriza.")
                .MaximumLength(ExcepcionRequisito.LongitudMaximaAutorizador);
        });
    }
}

/// <summary>
/// Guarda los cambios de requisitos de un contrato recién creado. Quien llama ya ha comprobado la capacidad y la autoridad sobre
/// el contrato, y tiene la transacción abierta. Lo que exige la ley (N1) no se deja de exigir ni de bloquear, venga de donde venga.
/// </summary>
public sealed class AplicadorRequisitosDelAlta(
    ISender mediador, IExcepcionRequisitoRepository excepciones, IPlantillasRequisitosQueryContext plantillas,
    IUnitOfWork unitOfWork, TimeProvider reloj)
{
    private const string MotivoDelAlta = "Decidido al dar de alta el contrato de acceso.";

    internal static Error SeleccionInvalida =>
        Error.Crear("ContratoAcceso.RequisitosDelAltaInvalidos", "Revisa los requisitos del contrato: alguno está repetido o ya no existe.");

    internal static Error ExigidoPorLey =>
        Error.Crear("ContratoAcceso.RequisitoExigidoPorLey", "Lo que exige la ley no se puede dejar de exigir.");

    public async Task<Result> AplicarAsync(
        ContratoAcceso contrato, RequisitosDelAlta cambios, Guid usuarioId, CancellationToken cancellationToken)
    {
        if (cambios.Vacio)
            return Result.Exito();
        if (!cambios.Coherente)
            return Result.Fallo(SeleccionInvalida);

        // Un contrato que ya ha llegado a su fin no admite ningún cambio, tampoco dejar de exigir un documento.
        var hoy = DiaDeNegocio.Hoy(reloj);
        var desde = hoy < contrato.FechaInicio ? contrato.FechaInicio : hoy;
        if (AjustesContrato.ExigirAjustable(contrato, desde, null) is { } noAjustable)
            return Result.Fallo(noAjustable);

        // La misma lectura que enseña el contrato guardado: solo las capas que le alcanzan y que ve quien da el alta.
        var lectura = await mediador.Send(new ObtenerRequisitosNoAplicaContratoQuery(contrato.Id), cancellationToken);
        if (lectura is null)
            return Result.Fallo(ContratoAccesoErrores.NoEncontrado);
        // Los de vehículos y máquinas no se ofrecen en el alta, así que tampoco se cambian desde ella.
        var porTipo = lectura.Requisitos.Where(r => !r.ExcluidoPorPais && r.Entidad != EntidadRequisito.VehiculoOMaquina).ToLookup(r => r.TipoDocumentoId);

        foreach (var cambio in cambios.NoExigidos)
        {
            var filas = porTipo[cambio.TipoDocumentoId].ToList();
            if (filas.Count == 0)
                return Result.Fallo(SeleccionInvalida);
            if (filas.Any(f => !f.AdmiteNoAplica))
                return Result.Fallo(ExigidoPorLey);
            // La exención nace hoy, pero en un contrato que empieza más tarde no puede acabar antes de que haya nada que eximir.
            if (cambio.VigenteHasta < contrato.FechaInicio)
                return Result.Fallo(NoAplicaRequisitoErrores.NoPermitido("No puede acabar antes del inicio del contrato."));

            var ids = filas.Select(f => f.RequisitoId).ToList();
            var requisitos = await plantillas.RequisitosPlantilla.Where(r => ids.Contains(r.Id)).ToListAsync(cancellationToken);
            if (requisitos.Count != ids.Count)
                return Result.Fallo(SeleccionInvalida);
            try
            {
                foreach (var requisito in requisitos)
                    excepciones.Agregar(ExcepcionRequisito.MarcarEnElAlta(contrato.Id,
                        requisito.HistorialEdiciones.ParaContrato(requisito, contrato.OrdenAltaRequisitos),
                        cambio.Motivo, cambio.AutorizadoPorNombre, usuarioId, cambio.VigenteHasta, hoy));
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                return Result.Fallo(NoAplicaRequisitoErrores.NoPermitido(ex.Message));
            }
        }
        if (cambios.NoExigidos.Count > 0)
            await unitOfWork.SaveChangesAsync(cancellationToken);

        // Los ajustes siguen las reglas de su comando, que se une a esta transacción.
        foreach (var cambio in cambios.Cambiados)
        {
            var filas = porTipo[cambio.TipoDocumentoId].ToList();
            if (filas.Count == 0)
                return Result.Fallo(SeleccionInvalida);
            if (!cambio.Obligatorio && filas.Any(f => !f.AdmiteNoAplica))
                return Result.Fallo(ExigidoPorLey);
            foreach (var fila in filas.Where(f => f.BloqueaAcceso != cambio.Obligatorio))
            {
                var ajuste = await mediador.Send(new CrearAjusteRequisitoContratoCommand(contrato.Id, fila.RequisitoId,
                    new ValoresModificadosRequisito(null, null, null, cambio.Obligatorio), null, null, MotivoDelAlta, desde, null),
                    cancellationToken);
                if (ajuste.EsFallido)
                    return Result.Fallo(ajuste.Error);
            }
        }
        foreach (var nuevo in cambios.Anadidos)
        {
            if (porTipo[nuevo.TipoDocumentoId].Any())
                return Result.Fallo(SeleccionInvalida);
            var ajuste = await mediador.Send(new CrearAjusteRequisitoContratoCommand(contrato.Id, null, null, nuevo.TipoDocumentoId,
                new AtributosInclusionRequisito(ModoVigenciaRequisito.LaPoneElDocumento, null, null, nuevo.Obligatorio,
                    TiposContratacion.Todos, false, null, AmbitoDocumentoRequisito.GeneralTec), MotivoDelAlta, desde, null),
                cancellationToken);
            if (ajuste.EsFallido)
                return Result.Fallo(ajuste.Error);
        }
        return Result.Exito();
    }
}
