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

    /// <summary>
    /// La base rechazó con su propio día lo que el dominio aceptó con el suyo (<see cref="AjusteRechazadoPorElDiaDeLaBaseException"/>):
    /// la medianoche de Madrid cayó en medio. Al repetirlo, el dominio decide con el día nuevo.
    /// </summary>
    public static Error DiaCambiado =>
        Error.Crear("AjusteRequisitoContrato.DiaCambiado", "El día ha cambiado mientras se guardaba: vuelve a intentarlo.");
}

/// <summary>Un ajuste con el contrato que ajusta.</summary>
internal sealed record AjusteYContrato(AjusteRequisitoContrato Ajuste, ContratoAcceso Contrato);

/// <summary>
/// Lo que comparten los Commands de ajustes: la autoridad sobre el contrato, el requisito visible que le alcanza, las fechas
/// que admite el contrato y el día de alta permitido.
/// </summary>
internal static class AjustesContrato
{
    /// <summary>
    /// El ajuste y su contrato, si quien escribe puede gestionar el contrato (<see cref="ContratoAccesoAutorizacion.GestionableAsync"/>);
    /// si no, nulo, igual que si no existiera. El contrato se lee bloqueado frente al cierre hasta el COMMIT
    /// (<see cref="IContratoAccesoRepository.ObtenerBloqueandoCierreAsync"/>), así que va dentro de la transacción del Command.
    /// </summary>
    public static async Task<AjusteYContrato?> GestionableAsync(
        IAjusteRequisitoContratoRepository ajustes, IContratoAccesoRepository contratos, IAlcanceDatosService alcance, Guid ajusteId,
        CancellationToken cancellationToken)
    {
        var ajuste = await ajustes.ObtenerPorIdAsync(ajusteId, cancellationToken);
        if (ajuste is null)
            return null;
        var contrato = await contratos.ObtenerBloqueandoCierreAsync(ajuste.ContratoAccesoId, cancellationToken);
        if (contrato is null || !await ContratoAccesoAutorizacion.GestionableAsync(contrato.ClienteEmpresarialId, alcance, cancellationToken))
            return null;
        return new AjusteYContrato(ajuste, contrato);
    }

    /// <summary>
    /// Lo que pide el contrato para dar de alta o cambiar un ajuste con esas fechas (<see cref="ContratoAcceso.ExigirAjustable"/>):
    /// abierto y sin pasar de su fin contratado.
    /// </summary>
    public static Error? ExigirAjustable(ContratoAcceso contrato, DateOnly primerDia, DateOnly? ultimoDia) =>
        Traducir(() => contrato.ExigirAjustable(primerDia, ultimoDia));

    /// <summary>
    /// <see cref="ExigirAjustable"/> para el primer día que se elige en el alta o en la edición de un ajuste que aún no ha
    /// empezado, que además no es anterior al inicio del contrato (<see cref="ContratoAcceso.ExigirAjustableDesde"/>).
    /// </summary>
    public static Error? ExigirAjustableDesde(ContratoAcceso contrato, DateOnly primerDia, DateOnly? ultimoDia) =>
        Traducir(() => contrato.ExigirAjustableDesde(primerDia, ultimoDia));

    private static Error? Traducir(Action guarda)
    {
        try
        {
            guarda();
            return null;
        }
        catch (InvalidOperationException ex)
        {
            return ContratoAccesoErrores.TransicionNoPermitida(ex.Message);
        }
        catch (ArgumentException ex)
        {
            return AjusteRequisitoContratoErrores.Invalido(ex.Message);
        }
    }

    /// <summary>
    /// El requisito que se modifica y su tipo de documento, solo si su plantilla es visible para quien escribe
    /// (<see cref="PlantillaRequisitosAutorizacion.FiltroDeLecturaAsync"/>: lo que no se ve tampoco se ajusta) y alcanza al
    /// contrato (<see cref="PlantillasQueAlcanzanContrato"/>), y un requisito activo que no sea de vehículo o maquinaria.
    /// Modificar un requisito que la resolución no lee no cambiaría nada.
    /// </summary>
    public static async Task<(RequisitoPlantilla? Requisito, TipoDocumento? Tipo, Error? Error)> RequisitoVisibleAsync(
        IPlantillasRequisitosQueryContext plantillas, IContratosAccesoQueryContext contratosContext, ITipoDocumentoRepository tipos,
        IAlcanceDatosService alcance, ContratoAcceso contrato, Guid requisitoId, CancellationToken cancellationToken)
    {
        if (await PlantillaRequisitosAutorizacion.FiltroDeLecturaAsync(alcance, cancellationToken) is not { } filtro)
            return (null, null, AjusteRequisitoContratoErrores.RequisitoNoEncontrado);

        var alcanzan = await PlantillasQueAlcanzanContrato.FiltrarAsync(
            PlantillaRequisitosAutorizacion.AplicarA(plantillas.PlantillasRequisitos, filtro), contratosContext, contrato, cancellationToken);
        var requisito = await plantillas.RequisitosPlantilla
            .Where(r => r.Id == requisitoId && r.Activo && r.Entidad != EntidadRequisito.VehiculoOMaquina
                && alcanzan.Any(p => p.Id == r.PlantillaId))
            .FirstOrDefaultAsync(cancellationToken);
        if (requisito is null)
            return (null, null, AjusteRequisitoContratoErrores.RequisitoNoEncontrado);
        requisito = requisito.HistorialEdiciones.ParaContrato(requisito, contrato.OrdenAltaRequisitos);
        var tipo = await tipos.ObtenerPorIdAsync(requisito.TipoDocumentoId, cancellationToken);
        return tipo is null ? (null, null, PlantillaRequisitosErrores.TipoDocumentoNoEncontrado) : (requisito, tipo, null);
    }
    /// <summary>
    /// El primer día con que se da de alta un ajuste nuevo (P-12, decisión del 2026-12-08): hoy como pronto, nunca en el pasado.
    /// No es el de la apertura que sustituye a un ajuste en vigor, que sigue empezando mañana (D-1 a, B15b-5: se acaba hoy el
    /// vigente y se abre otro desde mañana), ni el del inicio de uno que aún no ha empezado y se edita, que sigue después de hoy
    /// (<c>ExigirEditableAntesDeEmpezar</c>, y el propio Command si al cambiar el ámbito lo sustituye). Ni el dominio ni la base
    /// miran el inicio de un alta.
    /// </summary>
    public static Error? ExigirInicioDeAlta(DateOnly vigenteDesde, DateOnly hoy)
    {
        return vigenteDesde >= hoy
            ? null
            : AjusteRequisitoContratoErrores.Invalido("Un ajuste nuevo empieza hoy como pronto: lo ya vivido no cambia.");
    }

    /// <summary>
    /// Guarda y responde como error de negocio, no como un 500, el solape con otro ajuste (23P01) y el rechazo del disparador
    /// de «retirar con fecha» cuando su día no es el del dominio (<see cref="AjusteRequisitoContratoErrores.DiaCambiado"/>).
    /// Cada Command de ajustes guarda dentro de su transacción, que con el fallo deshace y vacía el contexto.
    /// <para>
    /// Por qué hay rechazo del disparador: el dominio decide con el día de Madrid de su reloj y el disparador con el del
    /// <c>now()</c> de la transacción. Como la transacción empieza con las lecturas del Command, antes de leer el reloj, el
    /// día de la base no pasa del del dominio y lo que el dominio acepta la base también lo acepta; solo un reloj de la base
    /// adelantado al de la aplicación, junto a la medianoche, lo rechaza. La traducción cubre ese resto y cualquier otro
    /// rechazo de esa función, que vigila las mismas reglas que el dominio ya comprobó.
    /// </para>
    /// </summary>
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
        catch (AjusteRechazadoPorElDiaDeLaBaseException)
        {
            return AjusteRequisitoContratoErrores.DiaCambiado;
        }
    }
}

/// <summary>
/// Da de alta un ajuste en un contrato de acceso (contrato de acceso § 4.1, capa 5): con <c>RequisitoId</c> y <c>Valores</c>
/// modifica un requisito de plantilla visible que alcanza al contrato; con <c>TipoDocumentoId</c> y <c>Atributos</c> incluye uno que ninguna capa pide.
/// Empieza hoy como pronto (<see cref="AjustesContrato.ExigirInicioDeAlta"/>), en un contrato abierto, no antes de su inicio
/// y sin pasar de su fin contratado (<see cref="ContratoAcceso.ExigirAjustableDesde"/>). Responde el Id del ajuste.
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
    IContratosAccesoQueryContext contratosContext, ITipoDocumentoRepository tipos, IAlcanceDatosService alcanceDatos, ICurrentUserService currentUserService,
    ITransaccionDeComando transaccion, IUnitOfWork unitOfWork, TimeProvider reloj, IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<CrearAjusteRequisitoContratoCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(CrearAjusteRequisitoContratoCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);

        var id = Guid.Empty;
        // En una transacción para que un choque con la exclusión por periodo (23P01) deshaga y vacíe el contexto.
        var resultado = await transaccion.EjecutarConRecuperacionAsync(async ct =>
        {
            // Bloqueado frente al cierre hasta el COMMIT: un cierre en curso se espera y entonces el contrato se lee cerrado.
            var contrato = await contratos.ObtenerBloqueandoCierreAsync(request.ContratoAccesoId, ct);
            if (contrato is null || !await ContratoAccesoAutorizacion.GestionableAsync(contrato.ClienteEmpresarialId, alcanceDatos, ct))
                return Result.Fallo(ContratoAccesoErrores.NoEncontrado);
            if (await currentUserService.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
                return Result.Fallo(ContratoAccesoErrores.SinUsuario);

            var hoy = DiaDeNegocio.De(reloj.GetUtcNow().UtcDateTime);
            if (AjustesContrato.ExigirInicioDeAlta(request.VigenteDesde, hoy) is { } inicioNoPermitido)
                return Result.Fallo(inicioNoPermitido);
            if (AjustesContrato.ExigirAjustableDesde(contrato, request.VigenteDesde, request.VigenteHasta) is { } noAjustable)
                return Result.Fallo(noAjustable);

            AjusteRequisitoContrato ajuste;
            if (request.RequisitoId is { } requisitoId)
            {
                var (requisito, tipo, error) = await AjustesContrato.RequisitoVisibleAsync(
                    plantillas, contratosContext, tipos, alcanceDatos, contrato, requisitoId, ct);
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
                    if (await RequisitosN1DelContrato.RebajaAlIncluirAsync(plantillas, contratosContext, contrato, tipo.Id, request.Atributos!, ct))
                        return Result.Fallo(AjusteRequisitoContratoErrores.Invalido("La inclusión rebajaría un requisito obligatorio."));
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
/// motivo y la vigencia, con un inicio que sigue después de hoy. Uno en vigor no se edita: se acaba hoy y se abre otro desde
/// mañana con los valores nuevos, en una sola transacción; <c>VigenteDesde</c> va nulo o es mañana. Las fechas nulas conservan
/// las del ajuste: <c>VigenteDesde</c> nulo, su inicio; <c>VigenteHasta</c> nulo, su fin, también en el sustituto de uno en
/// vigor. Dejarlo sin fin se pide aparte, con <c>QuitarFin</c> y sin <c>VigenteHasta</c>. <c>Valores</c> si el ajuste
/// modifica, <c>Atributos</c> si incluye. Como el alta, solo en un contrato abierto y sin pasar de su fin contratado; el
/// inicio de uno que aún no ha empezado no se mueve antes del del contrato (el sustituto desde mañana no lo mira). Responde
/// el Id del ajuste que lleva los valores nuevos: el mismo si se editó, el nuevo si se sustituyó. Una inclusión sin empezar
/// que cambia el ámbito del documento también se sustituye: se anula y se da de alta otra (CA-16).
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record CambiarAjusteRequisitoContratoCommand(
    Guid AjusteId, ValoresModificadosRequisito? Valores, AtributosInclusionRequisito? Atributos, string Motivo,
    DateOnly? VigenteDesde, DateOnly? VigenteHasta, Guid Version = default, bool QuitarFin = false)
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
        RuleFor(c => c.VigenteHasta).Null().When(c => c.QuitarFin)
            .WithMessage("Para dejar el ajuste sin fin no se indica último día.");
    }
}

public class CambiarAjusteRequisitoContratoCommandHandler(
    IAjusteRequisitoContratoRepository ajustes, IContratoAccesoRepository contratos, IPlantillasRequisitosQueryContext plantillas,
    IContratosAccesoQueryContext contratosContext, ITipoDocumentoRepository tipos, IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUserService, ITransaccionDeComando transaccion, IUnitOfWork unitOfWork, TimeProvider reloj,
    IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<CambiarAjusteRequisitoContratoCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(CambiarAjusteRequisitoContratoCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad);

        var id = Guid.Empty;
        var resultado = await transaccion.EjecutarAsync(async ct =>
        {
            if (await AjustesContrato.GestionableAsync(ajustes, contratos, alcanceDatos, request.AjusteId, ct)
                is not { Ajuste: var ajuste, Contrato: var contrato })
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
                (requisito, tipo, var error) = await AjustesContrato.RequisitoVisibleAsync(
                    plantillas, contratosContext, tipos, alcanceDatos, contrato, ajuste.RequisitoId!.Value, ct);
                if (error is not null)
                    return Result.Fallo(error);
            }
            else
            {
                tipo = await tipos.ObtenerPorIdAsync(ajuste.TipoDocumentoId!.Value, ct);
                if (tipo is null)
                    return Result.Fallo(PlantillaRequisitosErrores.TipoDocumentoNoEncontrado);
                try
                {
                    if (await RequisitosN1DelContrato.RebajaAlIncluirAsync(plantillas, contratosContext, contrato, tipo.Id, request.Atributos!, ct))
                        return Result.Fallo(AjusteRequisitoContratoErrores.Invalido("La inclusión rebajaría un requisito obligatorio."));
                }
                catch (ArgumentException ex)
                {
                    return Result.Fallo(AjusteRequisitoContratoErrores.Invalido(ex.Message));
                }
            }

            var hoy = DiaDeNegocio.De(reloj.GetUtcNow().UtcDateTime);
            // El nulo conserva el fin, como conserva el inicio; «sin fin» se pide con QuitarFin. Se lee antes de acabar el ajuste.
            var hasta = request.QuitarFin ? null : request.VigenteHasta ?? ajuste.VigenteHasta;
            if (ajuste.VigenteDesde > hoy)
            {
                var desde = request.VigenteDesde ?? ajuste.VigenteDesde;
                // Mover el inicio no lo lleva antes del contrato; conservarlo no obliga a corregir uno dado de alta antes de la guarda.
                var noAjustable = desde == ajuste.VigenteDesde
                    ? AjustesContrato.ExigirAjustable(contrato, desde, hasta)
                    : AjustesContrato.ExigirAjustableDesde(contrato, desde, hasta);
                if (noAjustable is not null)
                    return Result.Fallo(noAjustable);
                // Lo aceptado cuenta desde que se pide el ámbito específico (CA-16), nunca antes del alta del ajuste que lo pide
                // (NivelExigido.AceptadaDesdeUtc): si el ámbito cambia, se anula este y se da de alta otro, en vez de conservar
                // la fecha de alta del anterior.
                AjusteRequisitoContrato? conOtroAmbito = null;
                try
                {
                    if (!modifica && request.Atributos!.AmbitoDocumento != ajuste.AmbitoDocumento)
                    {
                        // El alta no mira el inicio; al sustituir a uno sin empezar vale la misma regla que al editarlo.
                        if (desde <= hoy)
                            return Result.Fallo(AjusteRequisitoContratoErrores.Invalido(
                                "Un ajuste que aún no ha empezado sigue empezando después de hoy: lo ya vivido no cambia."));
                        conOtroAmbito = AjusteRequisitoContrato.Incluir(
                            ajuste.ContratoAccesoId, tipo!, request.Atributos, request.Motivo, usuarioId, desde, hasta, hoy);
                        ajuste.Anular(request.Motivo, usuarioId, reloj.GetUtcNow().UtcDateTime);
                    }
                    else if (modifica)
                        ajuste.EditarModificacion(requisito!, tipo!, request.Valores!, request.Motivo, desde, hasta, hoy);
                    else
                        ajuste.EditarInclusion(tipo!, request.Atributos!, request.Motivo, desde, hasta, hoy);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                    return Result.Fallo(AjusteRequisitoContratoErrores.Invalido(ex.Message));
                }

                if (await AjustesContrato.GuardarAsync(unitOfWork, ct) is { } solape)
                    return Result.Fallo(solape);
                if (conOtroAmbito is not null)
                {
                    ajustes.Agregar(conOtroAmbito);
                    if (await AjustesContrato.GuardarAsync(unitOfWork, ct) is { } solapeDelNuevo)
                        return Result.Fallo(solapeDelNuevo);
                }

                id = (conOtroAmbito ?? ajuste).Id;
                return Result.Exito();
            }

            // En vigor (D-1 a): lo ya vivido no cambia; se acaba hoy y el cambio vale desde mañana.
            var manana = hoy.AddDays(1);
            if (request.VigenteDesde is { } pedido && pedido != manana)
                return Result.Fallo(AjusteRequisitoContratoErrores.Invalido(
                    "Un ajuste en vigor no se edita: se acaba hoy y el cambio vale desde mañana."));
            // Uno que acaba hoy (o ya acabó) no tiene días a partir de mañana: cambiarlo lo reabriría.
            if (hasta < manana || ajuste.VigenteHasta < manana)
                return Result.Fallo(AjusteRequisitoContratoErrores.Invalido(
                    "Este ajuste no tiene días a partir de mañana: lo ya vivido no cambia; para pedir algo nuevo, crea otro ajuste."));
            if (AjustesContrato.ExigirAjustable(contrato, manana, hasta) is { } noAjustableDesdeManana)
                return Result.Fallo(noAjustableDesdeManana);

            AjusteRequisitoContrato sustituto;
            try
            {
                sustituto = modifica
                    ? AjusteRequisitoContrato.Modificar(
                        ajuste.ContratoAccesoId, requisito!, tipo!, request.Valores!, request.Motivo, usuarioId, manana, hasta, hoy)
                    : AjusteRequisitoContrato.Incluir(
                        ajuste.ContratoAccesoId, tipo!, request.Atributos!, request.Motivo, usuarioId, manana, hasta, hoy);
                ajuste.Retirar(hoy);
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
/// nulo lo deja sin fin, es decir, hasta el fin del contrato. Es lo único que cambia en un ajuste en vigor (D-1 a). Acortarlo se
/// permite siempre; alargarlo, medido contra el fin efectivo (el propio o, si no tiene, el del contrato), pide un contrato
/// abierto y no pasar de su fin contratado (<see cref="ContratoAcceso.ExigirAjustable"/>).
/// Alargarlo sobre otro ajuste de la misma clave responde <see cref="AjusteRequisitoContratoErrores.Solapado"/>.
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
            if (await AjustesContrato.GestionableAsync(ajustes, contratos, alcanceDatos, request.AjusteId, ct)
                is not { Ajuste: var ajuste, Contrato: var contrato })
                return Result.Fallo(AjusteRequisitoContratoErrores.NoEncontrado);
            if (ConcurrenciaOptimista.Verificar(ajuste, request.Version, "este ajuste") is { } conflicto)
                return Result.Fallo(conflicto);
            if (ajuste.VigenteHasta == request.UltimoDia)
                return Result.Fallo(AjusteRequisitoContratoErrores.SinCambios);

            // Acortar se permite siempre. Alargar pide un contrato abierto y no pasar de su fin contratado. Se mide contra el fin
            // efectivo: sin fin es «hasta el fin del contrato» y, si el contrato tampoco tiene fin, sin límite.
            var finActual = ajuste.VigenteHasta ?? contrato.FechaFin;
            var finNuevo = request.UltimoDia ?? contrato.FechaFin;
            var alarga = finNuevo is { } nuevo ? finActual is { } actual && nuevo > actual : finActual is not null;
            if (alarga && AjustesContrato.ExigirAjustable(contrato, ajuste.VigenteDesde, request.UltimoDia) is { } noAjustable)
                return Result.Fallo(noAjustable);
            if (alarga && await ajustes.RebajaAlProrrogarAsync(contrato, ajuste, ct))
                return Result.Fallo(AjusteRequisitoContratoErrores.Invalido("La prórroga rebajaría un requisito obligatorio."));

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
    ICurrentUserService currentUserService, ITransaccionDeComando transaccion, IUnitOfWork unitOfWork, TimeProvider reloj,
    IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<AnularAjusteRequisitoContratoCommand, Result>
{
    public async Task<Result> Handle(AnularAjusteRequisitoContratoCommand request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);

        // En una transacción, como los demás Commands de ajustes: su now(), el día con que decide el disparador, es de antes
        // de leer el reloj (ver AjustesContrato.GuardarAsync). Fuera de ella, el now() sería el del guardado, posterior, y una
        // anulación de un ajuste que empieza mañana pedida segundos antes de la medianoche de Madrid la rechazaría la base.
        return await transaccion.EjecutarAsync(async ct =>
        {
            if (await AjustesContrato.GestionableAsync(ajustes, contratos, alcanceDatos, request.AjusteId, ct) is not { Ajuste: var ajuste })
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

            // Anular saca el ajuste de la exclusión por periodo: este guardado no choca con ella (23P01). Si el disparador lo
            // rechaza con su día, responde DiaCambiado y no anula nada.
            return await AjustesContrato.GuardarAsync(unitOfWork, ct) is { } error ? Result.Fallo(error) : Result.Exito();
        }, cancellationToken);
    }
}
