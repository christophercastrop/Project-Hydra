using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Acreditacion;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Common;
using FluentValidation;
using MediatR;

namespace CaeManager.Application.Asignaciones.Commands.ReactivarAsignacion;

/// <summary>
/// Reabre una asignación dada de baja: vuelve a dejar <c>FechaBaja</c> vacía
/// y conserva su <c>FechaAlta</c>. Es el «Deshacer» del aviso de baja
/// (FS-13, auditoría UX de flujos sin salida, 2026-09-24): antes, una baja
/// equivocada solo se corregía con un alta nueva, que partía la historia del
/// trabajador en ese centro en dos filas. Solo la reabre quien dio la baja, con autoridad
/// sobre el Centro y dentro del plazo de <see cref="IPlazoParaDeshacerBajaService"/>.
/// </summary>
[AreaDelEncargo("Asignaciones")]
public record ReactivarAsignacionCommand(Guid Id) : ICommand;

public class ReactivarAsignacionCommandValidator : AbstractValidator<ReactivarAsignacionCommand>
{
    public ReactivarAsignacionCommandValidator()
    {
        RuleFor(c => c.Id).NotEmpty();
    }
}

public class ReactivarAsignacionCommandHandler(
    IAsignacionRepository repositorio, IAutoridadAsignacionesService autoridad,
    IAltaAcreditacionesPlataformaService altaAcreditaciones, IUnitOfWork unitOfWork,
    ISerializacionAltasAcreditacionEmpresa serializacionAltas, IPlazoParaDeshacerBajaService plazo, TimeProvider reloj,
    // Opcional solo mientras la PR #2104 cambia los tests que construyen este handler: el contenedor siempre lo resuelve
    // (InvalidadorAlcanceInerte por defecto, el AlcanceDatosService del circuito en la Web). Issue #2118.
    IInvalidadorAlcance? invalidadorAlcance = null)
    : IRequestHandler<ReactivarAsignacionCommand, Result>
{
    public async Task<Result> Handle(ReactivarAsignacionCommand request, CancellationToken cancellationToken)
    {
        var pedidoUtc = reloj.GetUtcNow().UtcDateTime;
        var noEncontrada = Error.Crear("Asignacion.NoEncontrada", "No encontramos esta asignación.");

        var asignacion = await repositorio.ObtenerPorIdAsync(request.Id, cancellationToken);
        if (asignacion is null)
            return Result.Fallo(noEncontrada);

        // La autoridad es la de la baja, sobre el Centro (decisión de Chris, 2026-12-26). La del Trabajador no se puede
        // exigir: con la cartera acotada, la propia baja puede sacarlo de ella. Lo que impide traer a la cartera a un
        // Trabajador ajeno con una asignación vieja es el plazo de más abajo: solo quien la cerró, y acabando de cerrarla.
        // Mismo error que «no encontrada»: distinguirlo confirmaría la existencia de una asignación ajena.
        if (!await autoridad.PuedeModificarAsignacionesDelCentroAsync(asignacion.CentroId, cancellationToken))
            return Result.Fallo(noEncontrada);

        // Reabierta, vuelve a estar de alta en la plataforma del Centro, igual
        // que tras CrearAsignacionCommand: lo que el Centro empezó a exigir, o
        // lo que se subió, mientras estaba cerrada nace pendiente de acreditar.
        // Idempotente: lo ya acreditado antes de la baja no se duplica. Bajo la
        // misma serialización que CrearAsignacionCommand (revisión Codex de la
        // PR #2074, ronda 3, hallazgo 4). La autoridad se comprueba fuera para
        // rechazar pronto y otra vez dentro: el Centro no
        // cambia, pero la Asignación de Cartera que la decide sí pudo
        // revocarse mientras se esperaba el candado.
        return await serializacionAltas.EjecutarAsync(async ct =>
        {
            // Sin el alcance memoizado antes de esperar (en Blazor Server, el del circuito), igual que en
            // BloqueoRespuestaSugerida.ComprobarEnvioPorBuzonAsync (issue #2118).
            invalidadorAlcance?.Invalidar();
            if (!await autoridad.PuedeModificarAsignacionesDelCentroAsync(asignacion.CentroId, ct))
                return Result.Fallo(noEncontrada);

            // Bajo el candado, lo confirmado en la base: la de arriba, o la que el contexto (uno por circuito)
            // rastreara antes, puede ser la de antes de esperar. Con ella, una baja o una reapertura ajenas
            // confirmadas mientras tanto no se verían (revisión Codex de la PR #2074, ronda 4). En el reintento, que
            // empieza con el contexto vacío, la lectura consulta la base igualmente.
            var vigente = await repositorio.ObtenerPorIdActualizadoAsync(asignacion.Id, ct);
            if (vigente is null)
                return Result.Fallo(noEncontrada);
            if (vigente.EstaActiva)
                return Result.Fallo(Error.Crear("Asignacion.YaActiva", "Esta asignación ya está activa."));

            if (!await plazo.EstaAbiertoAsync(vigente, pedidoUtc, ct))
                return Result.Fallo(Error.Crear(
                    "Asignacion.PlazoDeshacerCerrado",
                    "Una baja solo la puede deshacer quien la dio, en los ocho segundos siguientes. Si fue un error, vuelve a asignar al trabajador."));

            if (await repositorio.ExisteActivaAsync(vigente.TrabajadorId, vigente.CentroId, ct))
                return Result.Fallo(Error.Crear(
                    "Asignacion.YaActiva", "Este trabajador ya está dado de alta en este centro."));

            // DEC-19: reabierta, la asignación ocupa [FechaAlta, ∞). Si otra fila
            // del mismo trío cae en ese rango —una alta posterior ya cerrada—, se
            // rechaza igual que en el alta. La propia fila no cuenta: su rango
            // cerrado está dentro del que se comprueba. Bajo el candado, como el
            // alta: otra alta o reapertura del mismo trío confirmada mientras esta
            // esperaba se ve.
            if (await repositorio.ExisteSolapeConOtraAsync(
                    vigente.Id, vigente.TrabajadorId, vigente.CentroId, vigente.FechaAlta, null, ct))
                return Result.Fallo(Error.Crear(
                    "Asignacion.SolapaConOtra",
                    "Este trabajador tiene otra asignación a este centro posterior a esta; no se puede reabrir."));

            vigente.ReactivarAlta();
            await altaAcreditaciones.AgregarPendientesAsync(new AltasConAcreditacion { Asignaciones = [vigente] }, ct);
            await unitOfWork.SaveChangesAsync(ct);
            return Result.Exito();
        }, cancellationToken);
    }
}
