using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.Requisitos.Commands.AjustesContrato;

/// <summary>Errores de los ajustes por contrato y requisito (B15b-5).</summary>
public static class AjusteRequisitoContratoErrores
{
    /// <summary>Un único error para «no existe» y «no lo ves»: la respuesta no sirve de oráculo de qué ajustes hay.</summary>
    public static Error NoEncontrado =>
        Error.Crear("AjusteRequisitoContrato.NoEncontrado", "El ajuste no existe o no tienes acceso.");

    public static Error RequisitoNoEncontrado =>
        Error.Crear("AjusteRequisitoContrato.RequisitoNoEncontrado", "El requisito no existe o no tienes acceso.");

    /// <summary>Dos ajustes de la misma clave valdrían a la vez algún día en el contrato (restricción de exclusión, 23P01).</summary>
    public static Error Solapado =>
        Error.Crear("AjusteRequisitoContrato.Solapado",
            "El contrato ya tiene un ajuste de ese requisito en alguna de esas fechas: acaba el que hay o elige otras fechas.");

    /// <summary>Mover el fin al día que ya tiene no cambia nada: se rechaza para que toda acción aceptada deje su auditoría.</summary>
    public static Error SinCambios =>
        Error.Crear("AjusteRequisitoContrato.SinCambios", "El ajuste ya acaba ese día.");

    public static Error Invalido(string mensaje) => Error.Crear("AjusteRequisitoContrato.Invalido", mensaje);
}

/// <summary>
/// Lo que comparten los Commands de ajustes: la autoridad sobre el contrato, el requisito visible que se modifica y el día de
/// alta permitido.
/// </summary>
internal static class AjustesContrato
{
    /// <summary>
    /// El ajuste, si quien escribe puede gestionar su contrato (<see cref="ContratoAccesoAutorizacion.GestionableAsync"/>);
    /// si no, nulo, igual que si no existiera.
    /// </summary>
    public static async Task<AjusteRequisitoContrato?> GestionableAsync(
        IAjusteRequisitoContratoRepository ajustes, IContratoAccesoRepository contratos, IAlcanceDatosService alcance, Guid ajusteId,
        CancellationToken cancellationToken)
    {
        var ajuste = await ajustes.ObtenerPorIdAsync(ajusteId, cancellationToken);
        if (ajuste is null)
            return null;
        var contrato = await contratos.ObtenerPorIdAsync(ajuste.ContratoAccesoId, cancellationToken);
        if (contrato is null || !await ContratoAccesoAutorizacion.GestionableAsync(contrato.ClienteEmpresarialId, alcance, cancellationToken))
            return null;
        return ajuste;
    }

    /// <summary>
    /// El requisito que se modifica y su tipo de documento, solo si su plantilla es visible para quien escribe
    /// (<see cref="PlantillaRequisitosAutorizacion.FiltroDeLecturaAsync"/>): lo que no se ve tampoco se ajusta.
    /// </summary>
    public static async Task<(RequisitoPlantilla? Requisito, TipoDocumento? Tipo, Error? Error)> RequisitoVisibleAsync(
        IPlantillasRequisitosQueryContext plantillas, ITipoDocumentoRepository tipos, IAlcanceDatosService alcance, Guid requisitoId,
        CancellationToken cancellationToken)
    {
        if (await PlantillaRequisitosAutorizacion.FiltroDeLecturaAsync(alcance, cancellationToken) is not { } filtro)
            return (null, null, AjusteRequisitoContratoErrores.RequisitoNoEncontrado);
        var visibles = PlantillaRequisitosAutorizacion.AplicarA(plantillas.PlantillasRequisitos, filtro);
        var requisito = await plantillas.RequisitosPlantilla
            .Where(r => r.Id == requisitoId && visibles.Any(p => p.Id == r.PlantillaId))
            .FirstOrDefaultAsync(cancellationToken);
        if (requisito is null)
            return (null, null, AjusteRequisitoContratoErrores.RequisitoNoEncontrado);
        var tipo = await tipos.ObtenerPorIdAsync(requisito.TipoDocumentoId, cancellationToken);
        return tipo is null ? (null, null, PlantillaRequisitosErrores.TipoDocumentoNoEncontrado) : (requisito, tipo, null);
    }

    /// <summary>
    /// El primer día con que se da de alta un ajuste nuevo (P-11): mañana como pronto, igual que la apertura que sustituye a uno
    /// en vigor (D-1 a) y que el inicio de uno que aún no ha empezado (<c>ExigirEditableAntesDeEmpezar</c>). Ni el dominio ni la
    /// base lo miran: este es el único punto.
    /// </summary>
    public static Error? ExigirInicioDeAlta(DateOnly vigenteDesde, DateOnly hoy)
    {
        // shortcut: depende de P-11/P-12 sin responder, cambiar cuando Chris decida
        return vigenteDesde > hoy
            ? null
            : AjusteRequisitoContratoErrores.Invalido("Un ajuste nuevo empieza mañana como pronto: lo ya vivido no cambia.");
    }

    /// <summary>Guarda y responde el solape con otro ajuste (23P01) como error de negocio.</summary>
    public static async Task<Error?> GuardarAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
            return null;
        }
        catch (DbUpdateException ex) when (RetirarConFechaContrato.EsSolape(ex))
        {
            return AjusteRequisitoContratoErrores.Solapado;
        }
    }
}

/// <summary>
/// Da de alta un ajuste en un contrato de acceso (contrato de acceso § 4.1, capa 5): con <c>RequisitoId</c> y <c>Valores</c>
/// modifica un requisito de plantilla visible; con <c>TipoDocumentoId</c> y <c>Atributos</c> incluye uno que ninguna capa pide.
/// Empieza mañana como pronto (<see cref="AjustesContrato.ExigirInicioDeAlta"/>). Responde el Id del ajuste.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record CrearAjusteRequisitoContratoCommand(
    Guid ContratoAccesoId, Guid? RequisitoId, ValoresModificadosRequisito? Valores, Guid? TipoDocumentoId,
    AtributosInclusionRequisito? Atributos, string Motivo, DateOnly VigenteDesde, DateOnly? VigenteHasta)
    : ICommand<Guid>, IComandoInbound;

public class CrearAjusteRequisitoContratoCommandValidator : AbstractValidator<CrearAjusteRequisitoContratoCommand>
{
    public CrearAjusteRequisitoContratoCommandValidator()
    {
        RuleFor(c => c.ContratoAccesoId).NotEmpty();
        RuleFor(c => c.Motivo).NotEmpty().MaximumLength(AjusteRequisitoContrato.LongitudMaximaMotivo);
        RuleFor(c => c)
            .Must(c => (c.RequisitoId is { } r && r != Guid.Empty && c.Valores is not null && c.TipoDocumentoId is null && c.Atributos is null)
                       || (c.TipoDocumentoId is { } t && t != Guid.Empty && c.Atributos is not null && c.RequisitoId is null && c.Valores is null))
            .WithMessage("Un ajuste modifica un requisito (requisito y valores) o incluye uno (tipo de documento y atributos), no las dos cosas.");
    }
}

public class CrearAjusteRequisitoContratoCommandHandler(
    IAjusteRequisitoContratoRepository ajustes, IContratoAccesoRepository contratos, IPlantillasRequisitosQueryContext plantillas,
    ITipoDocumentoRepository tipos, IAlcanceDatosService alcanceDatos, ICurrentUserService currentUserService,
    ITransaccionDeComando transaccion, IUnitOfWork unitOfWork, TimeProvider reloj, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<CrearAjusteRequisitoContratoCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(CrearAjusteRequisitoContratoCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);

        var id = Guid.Empty;
        // En una transacción para que un choque con la exclusión por periodo (23P01) deshaga y vacíe el contexto.
        var resultado = await transaccion.EjecutarAsync(async ct =>
        {
            var contrato = await contratos.ObtenerPorIdAsync(request.ContratoAccesoId, ct);
            if (contrato is null || !await ContratoAccesoAutorizacion.GestionableAsync(contrato.ClienteEmpresarialId, alcanceDatos, ct))
                return Result.Fallo(ContratoAccesoErrores.NoEncontrado);
            if (await currentUserService.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
                return Result.Fallo(ContratoAccesoErrores.SinUsuario);

            var hoy = DiaDeNegocio.De(reloj.GetUtcNow().UtcDateTime);
            if (AjustesContrato.ExigirInicioDeAlta(request.VigenteDesde, hoy) is { } inicioNoPermitido)
                return Result.Fallo(inicioNoPermitido);

            AjusteRequisitoContrato ajuste;
            if (request.RequisitoId is { } requisitoId)
            {
                var (requisito, tipo, error) = await AjustesContrato.RequisitoVisibleAsync(plantillas, tipos, alcanceDatos, requisitoId, ct);
                if (error is not null)
                    return Result.Fallo(error);
                try
                {
                    ajuste = AjusteRequisitoContrato.Modificar(
                        contrato.Id, requisito!, tipo!, request.Valores!, request.Motivo, usuarioId, request.VigenteDesde, request.VigenteHasta, hoy);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                    return Result.Fallo(AjusteRequisitoContratoErrores.Invalido(ex.Message));
                }
            }
            else
            {
                var tipo = await tipos.ObtenerPorIdAsync(request.TipoDocumentoId!.Value, ct);
                if (tipo is null)
                    return Result.Fallo(PlantillaRequisitosErrores.TipoDocumentoNoEncontrado);
                try
                {
                    ajuste = AjusteRequisitoContrato.Incluir(
                        contrato.Id, tipo, request.Atributos!, request.Motivo, usuarioId, request.VigenteDesde, request.VigenteHasta, hoy);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                    return Result.Fallo(AjusteRequisitoContratoErrores.Invalido(ex.Message));
                }
            }

            ajustes.Agregar(ajuste);
            if (await AjustesContrato.GuardarAsync(unitOfWork, ct) is { } solape)
                return Result.Fallo(solape);
            id = ajuste.Id;
            return Result.Exito();
        }, cancellationToken);

        return resultado.EsFallido ? Result.Fallo<Guid>(resultado.Error) : Result.Exito(id);
    }
}

/// <summary>
/// Cambia los valores de un ajuste (D-1 a, decisión del 2026-12-05). Uno que aún no ha empezado se edita: sus valores, el
/// motivo y la vigencia, con un inicio que sigue después de hoy (<c>VigenteDesde</c> nulo conserva el suyo). Uno en vigor no
/// se edita: se acaba hoy y se abre otro desde mañana con los valores nuevos, en una sola transacción; <c>VigenteDesde</c> va
/// nulo o es mañana. <c>Valores</c> si el ajuste modifica, <c>Atributos</c> si incluye. Responde el Id del ajuste que lleva los
/// valores nuevos: el mismo si se editó, el nuevo si se sustituyó.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record CambiarAjusteRequisitoContratoCommand(
    Guid AjusteId, ValoresModificadosRequisito? Valores, AtributosInclusionRequisito? Atributos, string Motivo,
    DateOnly? VigenteDesde, DateOnly? VigenteHasta, Guid Version = default)
    : ICommand<Guid>, IComandoInbound;

public class CambiarAjusteRequisitoContratoCommandValidator : AbstractValidator<CambiarAjusteRequisitoContratoCommand>
{
    public CambiarAjusteRequisitoContratoCommandValidator()
    {
        RuleFor(c => c.AjusteId).NotEmpty();
        RuleFor(c => c.Version).NotEmpty();
        RuleFor(c => c.Motivo).NotEmpty().MaximumLength(AjusteRequisitoContrato.LongitudMaximaMotivo);
        RuleFor(c => c)
            .Must(c => (c.Valores is null) != (c.Atributos is null))
            .WithMessage("Indica los valores de la modificación o los atributos de la inclusión, no las dos cosas.");
    }
}

public class CambiarAjusteRequisitoContratoCommandHandler(
    IAjusteRequisitoContratoRepository ajustes, IContratoAccesoRepository contratos, IPlantillasRequisitosQueryContext plantillas,
    ITipoDocumentoRepository tipos, IAlcanceDatosService alcanceDatos, ICurrentUserService currentUserService,
    ITransaccionDeComando transaccion, IUnitOfWork unitOfWork, TimeProvider reloj, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<CambiarAjusteRequisitoContratoCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(CambiarAjusteRequisitoContratoCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);

        var id = Guid.Empty;
        var resultado = await transaccion.EjecutarAsync(async ct =>
        {
            if (await AjustesContrato.GestionableAsync(ajustes, contratos, alcanceDatos, request.AjusteId, ct) is not { } ajuste)
                return Result.Fallo(AjusteRequisitoContratoErrores.NoEncontrado);
            if (ConcurrenciaOptimista.Verificar(ajuste, request.Version, "este ajuste") is { } conflicto)
                return Result.Fallo(conflicto);
            if (await currentUserService.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
                return Result.Fallo(ContratoAccesoErrores.SinUsuario);

            var modifica = ajuste.Clase == ClaseAjusteRequisito.Modificar;
            if (modifica != (request.Valores is not null))
                return Result.Fallo(AjusteRequisitoContratoErrores.Invalido(
                    "Los valores no son los de este ajuste: una modificación lleva valores y una inclusión, atributos."));

            RequisitoPlantilla? requisito = null;
            TipoDocumento? tipo;
            if (modifica)
            {
                (requisito, tipo, var error) = await AjustesContrato.RequisitoVisibleAsync(plantillas, tipos, alcanceDatos, ajuste.RequisitoId!.Value, ct);
                if (error is not null)
                    return Result.Fallo(error);
            }
            else
            {
                tipo = await tipos.ObtenerPorIdAsync(ajuste.TipoDocumentoId!.Value, ct);
                if (tipo is null)
                    return Result.Fallo(PlantillaRequisitosErrores.TipoDocumentoNoEncontrado);
            }

            var hoy = DiaDeNegocio.De(reloj.GetUtcNow().UtcDateTime);
            if (ajuste.VigenteDesde > hoy)
            {
                try
                {
                    var desde = request.VigenteDesde ?? ajuste.VigenteDesde;
                    if (modifica)
                        ajuste.EditarModificacion(requisito!, tipo!, request.Valores!, request.Motivo, desde, request.VigenteHasta, hoy);
                    else
                        ajuste.EditarInclusion(tipo!, request.Atributos!, request.Motivo, desde, request.VigenteHasta, hoy);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                    return Result.Fallo(AjusteRequisitoContratoErrores.Invalido(ex.Message));
                }

                if (await AjustesContrato.GuardarAsync(unitOfWork, ct) is { } solape)
                    return Result.Fallo(solape);
                id = ajuste.Id;
                return Result.Exito();
            }

            // En vigor (D-1 a): lo ya vivido no cambia; se acaba hoy y el cambio vale desde mañana.
            var manana = hoy.AddDays(1);
            if (request.VigenteDesde is { } pedido && pedido != manana)
                return Result.Fallo(AjusteRequisitoContratoErrores.Invalido(
                    "Un ajuste en vigor no se edita: se acaba hoy y el cambio vale desde mañana."));

            AjusteRequisitoContrato sustituto;
            try
            {
                ajuste.Retirar(hoy);
                sustituto = modifica
                    ? AjusteRequisitoContrato.Modificar(
                        ajuste.ContratoAccesoId, requisito!, tipo!, request.Valores!, request.Motivo, usuarioId, manana, request.VigenteHasta, hoy)
                    : AjusteRequisitoContrato.Incluir(
                        ajuste.ContratoAccesoId, tipo!, request.Atributos!, request.Motivo, usuarioId, manana, request.VigenteHasta, hoy);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return Result.Fallo(AjusteRequisitoContratoErrores.Invalido(ex.Message));
            }

            // Dos guardados en la misma transacción: la exclusión por periodo no es diferible, así que el fin de hoy tiene que
            // estar escrito antes de que entre el sustituto desde mañana, sin depender del orden en que EF emita las órdenes.
            if (await AjustesContrato.GuardarAsync(unitOfWork, ct) is { } solapeAlAcabar)
                return Result.Fallo(solapeAlAcabar);
            ajustes.Agregar(sustituto);
            if (await AjustesContrato.GuardarAsync(unitOfWork, ct) is { } solapeAlAbrir)
                return Result.Fallo(solapeAlAbrir);
            id = sustituto.Id;
            return Result.Exito();
        }, cancellationToken);

        return resultado.EsFallido ? Result.Fallo<Guid>(resultado.Error) : Result.Exito(id);
    }
}

/// <summary>
/// Mueve el último día de un ajuste (<see cref="AjusteRequisitoContrato.Acabar"/>): hoy o después, nunca antes de su inicio;
/// nulo lo deja sin fin. Es lo único que cambia en un ajuste en vigor (D-1 a). Alargarlo sobre otro ajuste de la misma clave
/// responde <see cref="AjusteRequisitoContratoErrores.Solapado"/>.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record AcabarAjusteRequisitoContratoCommand(Guid AjusteId, DateOnly? UltimoDia, Guid Version = default)
    : ICommand, IComandoInbound;

public class AcabarAjusteRequisitoContratoCommandValidator : AbstractValidator<AcabarAjusteRequisitoContratoCommand>
{
    public AcabarAjusteRequisitoContratoCommandValidator()
    {
        RuleFor(c => c.AjusteId).NotEmpty();
        RuleFor(c => c.Version).NotEmpty();
    }
}

public class AcabarAjusteRequisitoContratoCommandHandler(
    IAjusteRequisitoContratoRepository ajustes, IContratoAccesoRepository contratos, IAlcanceDatosService alcanceDatos,
    ITransaccionDeComando transaccion, IUnitOfWork unitOfWork, TimeProvider reloj, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<AcabarAjusteRequisitoContratoCommand, Result>
{
    public async Task<Result> Handle(AcabarAjusteRequisitoContratoCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        // En una transacción: alargar el fin puede chocar con la exclusión por periodo (23P01), y el fallo deshace y vacía el contexto.
        return await transaccion.EjecutarAsync(async ct =>
        {
            if (await AjustesContrato.GestionableAsync(ajustes, contratos, alcanceDatos, request.AjusteId, ct) is not { } ajuste)
                return Result.Fallo(AjusteRequisitoContratoErrores.NoEncontrado);
            if (ConcurrenciaOptimista.Verificar(ajuste, request.Version, "este ajuste") is { } conflicto)
                return Result.Fallo(conflicto);
            if (ajuste.VigenteHasta == request.UltimoDia)
                return Result.Fallo(AjusteRequisitoContratoErrores.SinCambios);

            try
            {
                ajuste.Acabar(request.UltimoDia, DiaDeNegocio.De(reloj.GetUtcNow().UtcDateTime));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return Result.Fallo(AjusteRequisitoContratoErrores.Invalido(ex.Message));
            }

            return await AjustesContrato.GuardarAsync(unitOfWork, ct) is { } solape ? Result.Fallo(solape) : Result.Exito();
        }, cancellationToken);
    }
}

/// <summary>
/// Anula un ajuste que aún no ha empezado (<see cref="AjusteRequisitoContrato.Anular"/>), con motivo: no cuenta ningún día y
/// la fila ya no cambia. Uno en vigor no se anula, porque borraría días vividos (D-1 a): se acaba.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record AnularAjusteRequisitoContratoCommand(Guid AjusteId, string Motivo, Guid Version = default)
    : ICommand, IComandoInbound;

public class AnularAjusteRequisitoContratoCommandValidator : AbstractValidator<AnularAjusteRequisitoContratoCommand>
{
    public AnularAjusteRequisitoContratoCommandValidator()
    {
        RuleFor(c => c.AjusteId).NotEmpty();
        RuleFor(c => c.Version).NotEmpty();
        RuleFor(c => c.Motivo).NotEmpty().MaximumLength(AjusteRequisitoContrato.LongitudMaximaMotivoAnulacion);
    }
}

public class AnularAjusteRequisitoContratoCommandHandler(
    IAjusteRequisitoContratoRepository ajustes, IContratoAccesoRepository contratos, IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUserService, IUnitOfWork unitOfWork, TimeProvider reloj, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<AnularAjusteRequisitoContratoCommand, Result>
{
    public async Task<Result> Handle(AnularAjusteRequisitoContratoCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        if (await AjustesContrato.GestionableAsync(ajustes, contratos, alcanceDatos, request.AjusteId, cancellationToken) is not { } ajuste)
            return Result.Fallo(AjusteRequisitoContratoErrores.NoEncontrado);
        if (ConcurrenciaOptimista.Verificar(ajuste, request.Version, "este ajuste") is { } conflicto)
            return Result.Fallo(conflicto);
        if (await currentUserService.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
            return Result.Fallo(ContratoAccesoErrores.SinUsuario);

        try
        {
            ajuste.Anular(request.Motivo, usuarioId, reloj.GetUtcNow().UtcDateTime);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return Result.Fallo(AjusteRequisitoContratoErrores.Invalido(ex.Message));
        }

        // Anular saca el ajuste de la exclusión por periodo: este guardado no puede chocar con ella (23P01).
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return Result.Exito();
    }
}
