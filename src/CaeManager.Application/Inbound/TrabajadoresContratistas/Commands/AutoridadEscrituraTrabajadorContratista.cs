using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.TrabajadoresContratistas.Commands;

/// <param name="SinCambios">Los datos ya eran esos: no se escribió nada.</param>
/// <param name="ContratosPorConfirmar">Los contratos elegidos que ya esperaban confirmación: siguen por confirmar.</param>
public sealed record ResultadoEscrituraTrabajadorContratista(
    Guid TrabajadorId, bool SinCambios, IReadOnlyList<Guid> ContratosPorConfirmar);

/// <summary>
/// La autoridad común del alta y la corrección de un Trabajador de una Empresa contratista (Chris, 2026-12-24, R1 a R5).
/// En este orden y antes de leer ningún dato: <see cref="CapacidadInbound.GestionarInbound"/>; el interruptor
/// (<see cref="DisponibilidadEscrituraTrabajadoresContratistas"/>, y sin registrar se rechaza); el lado de gestión; ninguna
/// Sesión Privilegiada ni impersonación; y cada contrato, el de la relación y los de destino, dentro del ámbito efectivo y
/// con su Centro visible. Después, en una transacción, bloquea la cartera como <c>DecidirAsignacionTrabajadorCommand</c> y
/// vuelve a comprobar interruptor y ámbito antes de la función, y el ámbito otra vez después. Con el ámbito va siempre el Centro
/// de los contratos en los que entra el Trabajador (<see cref="RecepcionDelCentro"/>): de baja, no se admite; corregir a quien ya
/// estaba en él, sí.
/// <para>
/// Toda respuesta de la función que no aborta la transacción se confirma, también la negativa: un documento que ya existe
/// queda registrado y cuenta para el límite de intentos, y deshacer la transacción borraría las dos cosas. Se convierte en
/// error después del COMMIT.
/// </para>
/// </summary>
public abstract class AutoridadEscrituraTrabajadorContratista(
    IAutorizacionInbound autorizacionInbound,
    IAlcanceDatosService alcanceDatos,
    ISesionPrivilegiadaActual sesionPrivilegiada,
    IActorAuditoria actorAuditoria,
    IContratosAccesoQueryContext contratosContext,
    IEscritorTrabajadoresContratistas escritor,
    ITransaccionDeComando transaccion,
    IInvalidadorAlcance invalidadorAlcance,
    DisponibilidadEscrituraTrabajadoresContratistas? disponibilidad)
{
    protected IEscritorTrabajadoresContratistas Escritor { get; } = escritor;

    /// <param name="esAlta">El Trabajador también entra por <paramref name="contratoAccesoId"/>, no solo por los de destino.</param>
    protected async Task<Result<ResultadoEscrituraTrabajadorContratista>> EscribirAsync(
        Guid trabajadorId, Guid contratoAccesoId, IReadOnlyList<Guid> contratosDestino, bool esAlta,
        Func<IReadOnlyList<DestinoTrabajadorContratista>, ViaDeRegistro, CancellationToken, Task<EscrituraTrabajadorLeida>> escribir,
        CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Fallo(AutorizacionInboundErrores.SinCapacidad);
        if (disponibilidad is not { Disponible: true })
            return Fallo(EscrituraTrabajadorContratistaErrores.NoDisponible);
        if (!await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return Fallo(AutorizacionInboundErrores.SinCapacidad);
        if (await sesionPrivilegiada.RevalidarAsync(cancellationToken) is not null)
            return Fallo(EscrituraTrabajadorContratistaErrores.SinActuarEnNombreDeOtro);

        var actor = await actorAuditoria.ObtenerAsync();
        if (actor.ActorRealUsuarioId is not { } usuarioId
            || (actor.UsuarioSimuladoId is { } simulado && simulado != usuarioId)
            || ViaDe(actor) is not { } via)
            return Fallo(EscrituraTrabajadorContratistaErrores.SinActuarEnNombreDeOtro);

        Guid[] contratos = [.. contratosDestino.Append(contratoAccesoId).Distinct()];
        Guid[] entradas = esAlta ? contratos : [.. contratosDestino.Distinct()];
        if (await ComprobarAmbitoAsync(usuarioId, contratos, entradas, null, cancellationToken) is { } fueraDeAmbito)
            return Fallo(fueraDeAmbito);

        // Fuera del bloque que se reintenta: repetir no puede crear otra asignación.
        var destinos = contratosDestino.Distinct()
            .Select(c => new DestinoTrabajadorContratista(c, IdentificadorEntidad.Nuevo()))
            .ToList();
        EscrituraTrabajadorLeida? leida = null;
        // Solo se repite con la reversión acreditada: un intento confirmado ya contó para el límite. La auditoría la escribe la
        // función, fuera de EF, así que una confirmación sin respuesta no se puede atribuir y sale como incierta.
        var resultado = await transaccion.EjecutarConRecuperacionAsync(async ct =>
        {
            leida = null;
            if (disponibilidad is not { Disponible: true })
                return Result.Fallo(EscrituraTrabajadorContratistaErrores.NoDisponible);
            var bloqueados = await Escritor.BloquearCarteraAsync(usuarioId, ct);
            if (await ComprobarAmbitoAsync(usuarioId, contratos, entradas, bloqueados, ct) is { } errorInicial)
                return Result.Fallo(errorInicial);

            var respuesta = await escribir(destinos, via, ct);

            // Con estas dos la transacción queda abortada en PostgreSQL: no se lee nada más y se deshace.
            if (respuesta.Respuesta == RespuestaEscrituraTrabajador.Denegado)
                return Result.Fallo(AutorizacionInboundErrores.SinCapacidad);
            if (respuesta.Respuesta == RespuestaEscrituraTrabajador.LimiteDeIntentos)
                return Result.Fallo(EscrituraTrabajadorContratistaErrores.LimiteDeIntentos);

            // La función también puede esperar. Quien perdió el ámbito no guarda ni conoce la respuesta.
            if (await ComprobarAmbitoAsync(usuarioId, contratos, entradas, bloqueados, ct) is { } errorFinal)
                return Result.Fallo(errorFinal);
            leida = respuesta;
            return Result.Exito();
        }, cancellationToken);
        if (resultado.EsFallido)
            return Fallo(resultado.Error);

        return leida!.Respuesta switch
        {
            RespuestaEscrituraTrabajador.Creado or RespuestaEscrituraTrabajador.Corregido =>
                Result.Exito(new ResultadoEscrituraTrabajadorContratista(trabajadorId, false, leida.ContratosPorConfirmar)),
            RespuestaEscrituraTrabajador.SinCambios =>
                Result.Exito(new ResultadoEscrituraTrabajadorContratista(trabajadorId, true, leida.ContratosPorConfirmar)),
            RespuestaEscrituraTrabajador.Conflicto => Fallo(EscrituraTrabajadorContratistaErrores.Conflicto),
            RespuestaEscrituraTrabajador.DniExistente => Fallo(EscrituraTrabajadorContratistaErrores.DniExistente),
            RespuestaEscrituraTrabajador.SuperaCupo => Fallo(EscrituraTrabajadorContratistaErrores.LimiteLleno),
            _ => Fallo(EscrituraTrabajadorContratistaErrores.NoEncontrada),
        };
    }

    private static Result<ResultadoEscrituraTrabajadorContratista> Fallo(Error error) =>
        Result.Fallo<ResultadoEscrituraTrabajadorContratista>(error);

    // La misma vía que la auditoría general: el encargo, si sube el techo del rol; si no, la del acceso. Las demás no escriben.
    private static ViaDeRegistro? ViaDe(ActorAuditoria actor) =>
        actor.EncargoAdministracionId is { } encargo
            ? new ViaDeRegistro(TipoViaAccesoAuditoria.EncargoAdministracion, encargo)
            : (TipoViaAccesoAuditoria)actor.Via is TipoViaAccesoAuditoria.Normal or TipoViaAccesoAuditoria.OperacionDelegada
                ? new ViaDeRegistro((TipoViaAccesoAuditoria)actor.Via, actor.ViaAccesoId)
                : null;

    /// <summary>
    /// Todos los contratos existen, están en el ámbito efectivo y su Centro se ve; null si es así. Con
    /// <paramref name="bloqueados"/>, los que retuvo <paramref name="usuarioId"/>, sin nada
    /// memorizado y contando solo a los miembros del equipo que quedaron bloqueados. Solo después de eso se dice si está de baja
    /// el Centro de alguna de las <paramref name="entradas"/>.
    /// </summary>
    private async Task<Error?> ComprobarAmbitoAsync(
        Guid usuarioId, Guid[] contratos, Guid[] entradas, IReadOnlySet<Guid>? bloqueados, CancellationToken cancellationToken)
    {
        if (bloqueados is null)
            return await TodosVisiblesAsync(null) ? await CentroDeBajaAsync() : EscrituraTrabajadorContratistaErrores.NoEncontrada;

        invalidadorAlcance.Invalidar();
        var equipo = new EquipoBloqueado(usuarioId, bloqueados);
        if (await TodosVisiblesAsync(equipo))
            return await CentroDeBajaAsync();
        if (!equipo.HayIncorporaciones)
            return EscrituraTrabajadorContratistaErrores.NoEncontrada;

        // Esta lectura solo distingue el error. Nunca autoriza el intento ni amplía los bloqueos.
        try
        {
            invalidadorAlcance.Invalidar();
            return await TodosVisiblesAsync(null)
                ? EscrituraTrabajadorContratistaErrores.CambioDeEquipo
                : EscrituraTrabajadorContratistaErrores.NoEncontrada;
        }
        finally
        {
            invalidadorAlcance.Invalidar();
        }

        async Task<Error?> CentroDeBajaAsync() =>
            await contratosContext.ContratosAcceso.AsNoTracking().Where(c => entradas.Contains(c.Id))
                .ConCentroVigente(contratosContext).CountAsync(cancellationToken) == entradas.Length
                ? null
                : EscrituraTrabajadorContratistaErrores.CentroDeBaja;

        async Task<bool> TodosVisiblesAsync(EquipoBloqueado? delEquipo)
        {
            var filas = await contratosContext.ContratosAcceso.AsNoTracking()
                .Where(c => contratos.Contains(c.Id))
                .Select(c => new { c.ClienteEmpresarialId, c.CentroId })
                .ToListAsync(cancellationToken);
            if (filas.Count != contratos.Length)
                return false;
            foreach (var fila in filas.Distinct())
            {
                if (!await ContratoAccesoAutorizacion.VisibleAsync(fila.ClienteEmpresarialId, alcanceDatos, cancellationToken, delEquipo)
                    || !await alcanceDatos.CentroVisibleAsync(fila.CentroId, cancellationToken))
                    return false;
            }
            return true;
        }
    }
}