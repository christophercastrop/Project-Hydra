using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.AsignarTrabajadoresContratoAcceso;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.RetirarTrabajadorContratoAcceso;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerAsignacionesContratoTec;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerQuienLee;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Trabajadores;
using CaeManager.Web.Features.Inbound.TenantTec.Recursos;
using MediatR;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

/// <summary>
/// Un Trabajador asignado al contrato. <paramref name="Documento"/> llega ya enmascarado (cuatro últimos caracteres), y
/// <paramref name="TipoDocumento"/> dice si es DNI, NIE o pasaporte. <paramref name="Rechazada"/>: el Cliente empresarial la
/// rechazó; se enseña con su fecha y sin motivo, sin acción de retirar, y se vuelve a asignar (tablero 4).
/// <paramref name="Empresa"/>: la Empresa empleadora.
/// </summary>
public sealed record AsignacionTec(
    Guid AsignacionId,
    string Trabajador,
    string? Puesto,
    string Documento,
    TipoDocumentoTrabajador? TipoDocumento,
    bool Confirmada,
    bool Rechazada = false,
    DateOnly? RechazadaEl = null,
    string? FechaAsignacion = null,
    string Empresa = "");

/// <summary>
/// Un Trabajador de la Empresa contratista en el drawer «Asignar Trabajadores»; <paramref name="Documento"/> llega enmascarado.
/// <paramref name="Empresa"/>: su Empresa empleadora.
/// </summary>
public sealed record TrabajadorAsignableTec(
    Guid TrabajadorId, string Trabajador, string? Puesto, bool YaAsignado, string Documento = "",
    TipoDocumentoTrabajador? TipoDocumento = null, string Empresa = "");

/// <summary>
/// El contrato de acceso visto desde la Empresa contratista, con sus asignaciones (tablero 2.1). <paramref name="PuedeAsignar"/>
/// es la autoridad de los Commands de asignar: sin ella la página no ofrece «Asignar Trabajadores».
/// </summary>
public sealed record DetalleContratoTec(
    Guid ContratoAccesoId,
    Guid CentroId,
    string Centro,
    string Cliente,
    string? EmpresaPropia,
    EstadoContratoTec Estado,
    DateOnly FechaInicio,
    DateOnly? FechaFin,
    IReadOnlyList<AsignacionTec> Asignaciones,
    IReadOnlyList<TrabajadorAsignableTec> Trabajadores,
    bool PuedeAsignar = false,
    EstadoEntregaTec Entrega = EstadoEntregaTec.NoDisponible)
{
    public int Pendientes => Asignaciones.Count(a => !a.Confirmada && !a.Rechazada);
}

/// <summary>Cómo acabó «Asignar Trabajadores»: todo o nada (tablero 2.4), sin permiso para asignar o sin plazas.</summary>
public enum ResultadoAsignacionTec
{
    Hecho,
    Error,
    SinPermiso,

    /// <summary>No caben en el límite de la Empresa contratista: no se asignó a nadie.</summary>
    LimiteDeLaEmpresa,

    /// <summary>No caben en el límite de una subcontratista: no se asignó a nadie.</summary>
    LimiteDeLaSubcontratista,
}

/// <summary>
/// Cómo acabó «Retirar asignación» (tablero 4). Todo menos <see cref="Hecho"/> es definitivo: el Command respondió y no cambió
/// nada. Un desenlace incierto no es un valor de esta lista: es una excepción de <see cref="IAsignacionesContratoTenantTec.RetirarAsync"/>.
/// </summary>
public enum ResultadoRetiradaTec
{
    Hecho,

    /// <summary>La asignación ya estaba retirada (otra persona de la organización, o una retirada anterior).</summary>
    YaRetirada,

    EstadoCambiado,

    /// <summary>No existe o es de otro Tenant: el mismo resultado para las dos, como en el Command.</summary>
    NoEncontrada,

    /// <summary>Quien retira no es Administrador con su propia cuenta de la Empresa contratista, o actúa en nombre de otro.</summary>
    SinAutoridad,

    /// <summary>Cualquier otro rechazo. <see cref="RespuestaRetiradaTec.Motivo"/> lleva el texto si es de los que se enseñan tal cual.</summary>
    Fallo,
}

/// <param name="Resultado">Cómo acabó.</param>
/// <param name="Motivo">
/// Solo con <see cref="ResultadoRetiradaTec.Fallo"/>: el motivo ya traducido con los recursos de la pantalla, solo para los códigos
/// de rechazo conocidos. Nunca es el texto del servidor tal cual: sin motivo conocido es null y la pantalla usa su texto genérico.
/// </param>
public sealed record RespuestaRetiradaTec(ResultadoRetiradaTec Resultado, string? Motivo = null);

/// <summary>
/// Detalle del contrato de acceso de la Empresa contratista y la asignación de sus Trabajadores (maqueta «Acceso a Centros ·
/// confirmar, asignar y emitir», tableros 2.1, 2.2 y 2.4) y la retirada de una asignación (tablero 4).
/// </summary>
public interface IAsignacionesContratoTenantTec
{
    Task<CotejoAsignacionTecDto?> CotejarAsync(Guid contratoId, Guid asignacionId, CancellationToken ct = default);

    /// <summary>
    /// El contrato con sus asignaciones. Si se puede asignar, consulta la entrega para el aviso del formulario.
    /// Antes de retirar, solo hace falta ese aviso si cambia la confirmación y la página conserva el detalle releído.
    /// Devuelve null si el contrato no existe, no es de un Cliente empresarial de quien mira o quien mira no puede verlo.
    /// </summary>
    Task<DetalleContratoTec?> ObtenerAsync(Guid contratoAccesoId, AsignacionTec? aRetirar = null, CancellationToken ct = default);

    Task<ResultadoAsignacionTec> AsignarAsync(Guid contratoAccesoId, Guid centroId, IReadOnlyList<Guid> trabajadorIds, CancellationToken ct = default);

    /// <summary>
    /// Si la cuenta de quien mira es Administrador del propio Tenant TEC: decide si la fila ofrece «Retirar asignación» o la enseña
    /// deshabilitada con su motivo. No es la autoridad (esa es la del Command), solo lo que la pantalla enseña. Distinto de
    /// <see cref="DetalleContratoTec.PuedeAsignar"/>, que además exige que el contrato admita asignaciones: retirar vale con el
    /// contrato ya no vigente. La página solo llama a este método si no se puede asignar. En caso contrario, la autoridad ya
    /// está comprobada y <see cref="ObtenerQuienLeeQuery"/> se usa para el aviso de entrega. Si este método lanza, la página
    /// conserva el detalle y deshabilita la retirada con su explicación.
    /// </summary>
    Task<bool> PuedeRetirarAsync(CancellationToken ct = default);

    /// <summary>
    /// Retira la asignación. Devuelve el desenlace que respondió el Command; si el servicio lanza, el desenlace es incierto y
    /// quien llama no debe afirmar ni éxito ni fracaso.
    /// </summary>
    Task<RespuestaRetiradaTec> RetirarAsync(AsignacionTec fila, CancellationToken ct = default);
}

/// <summary>
/// Con datos reales: el detalle sale de <see cref="ObtenerAsignacionesContratoTecQuery"/> y asignar es
/// <see cref="AsignarTrabajadoresContratoAccesoCommand"/>, todo o nada; retirar es <see cref="RetirarTrabajadorContratoAccesoCommand"/>
/// y si la cuenta puede retirar sale de <see cref="ObtenerQuienLeeQuery"/> (<c>TieneCuentaPropiaAdministradora</c>). La autoridad
/// (solo un Administrador con cuenta propia del Tenant TEC) la deciden los handlers; aquí solo se traduce.
/// </summary>
public sealed class AsignacionesContratoTenantTecConBackend(IMediator mediator, IStringLocalizer<TextosInboundTenantTec> textos)
    : IAsignacionesContratoTenantTec
{
    public async Task<CotejoAsignacionTecDto?> CotejarAsync(Guid contratoId, Guid asignacionId, CancellationToken ct = default)
    {
        var detalle = await mediator.Send(new ObtenerAsignacionesContratoTecQuery(contratoId)
        {
            AsignacionParaCotejoId = asignacionId,
        }, ct);
        return detalle?.Cotejo;
    }

    /// <summary>
    /// Fallos que dicen que la cuenta de quien mira no puede asignar: el drawer pasa al estado «Sin permiso» de 2.4. Una Sesión
    /// Privilegiada o una impersonación no está aquí, como en <see cref="ContratosAccesoTenantTecConBackend"/>: depende de la
    /// sesión, no de la cuenta, y cae al estado de error.
    /// </summary>
    private static readonly HashSet<string> CodigosSinPermiso =
    [
        AutorizacionLecturaAutoridad.SoloAdministrador.Codigo,
        DecisionesTenantTecErrores.SoloAdministradorConCuentaPropia.Codigo,
    ];

    /// <summary>
    /// Fallos de retirar que son falta de autoridad: los dos de la cuenta y el de actuar en nombre de otro (Sesión Privilegiada o
    /// impersonación), que la maqueta explica con el mismo texto («con su propia cuenta»). A diferencia de asignar, aquí este
    /// último también es falta de autoridad: retirar no tiene un estado de error distinto para él.
    /// </summary>
    private static readonly HashSet<string> CodigosSinAutoridadParaRetirar =
    [
        AutorizacionLecturaAutoridad.SoloAdministrador.Codigo,
        DecisionesTenantTecErrores.SoloAdministradorConCuentaPropia.Codigo,
        DecisionesTenantTecErrores.SinActuarEnNombreDeOtro.Codigo,
    ];

    public async Task<DetalleContratoTec?> ObtenerAsync(Guid contratoAccesoId, AsignacionTec? aRetirar = null, CancellationToken ct = default)
    {
        var dto = await mediator.Send(new ObtenerAsignacionesContratoTecQuery(contratoAccesoId), ct);
        var mostrarDetalle = aRetirar is null || dto?.Asignaciones.Any(a =>
            a.AsignacionId == aRetirar.AsignacionId && a.Confirmada != aRetirar.Confirmada) == true;
        return dto is null
            ? null
            : new DetalleContratoTec(
                dto.ContratoAccesoId,
                dto.CentroId,
                dto.CentroNombre ?? textos["McCentroSinNombre"].Value,
                dto.NombreTce ?? textos["QlClienteSinNombre"].Value,
                dto.EmpresaPropia,
                ContratosAccesoTenantTecConBackend.Traducir(dto.Estado),
                dto.FechaInicio,
                dto.FechaFin,
                dto.Asignaciones
                    .Select(a => new AsignacionTec(a.AsignacionId, $"{a.Nombre} {a.Apellidos}".Trim(), a.Puesto, a.Documento, a.TipoDocumento,
                        a.Confirmada, a.Rechazada, a.RechazadaEl, Empresa: a.Empresa))
                    .ToList(),
                dto.Trabajadores
                    .Select(t => new TrabajadorAsignableTec(t.TrabajadorId, $"{t.Nombre} {t.Apellidos}".Trim(), t.Puesto, t.YaAsignado, t.Documento,
                        t.TipoDocumento, t.Empresa))
                    .ToList(),
                dto.PuedeAsignar,
                dto.PuedeAsignar && mostrarDetalle
                    ? (await EntregaDocumentalTec.ConsultarAsync(mediator, ct)).ParaContrato(dto.ContratoAccesoId)
                    : EstadoEntregaTec.NoDisponible);
    }

    public async Task<ResultadoAsignacionTec> AsignarAsync(
        Guid contratoAccesoId, Guid centroId, IReadOnlyList<Guid> trabajadorIds, CancellationToken ct = default)
    {
        // El tope del validador también aquí: el drawer no deja pasar de él, y una tanda mayor no llega al Command.
        if (trabajadorIds.Count is 0 || trabajadorIds.Count > AsignarTrabajadoresContratoAccesoCommandValidator.MaximoPorPeticion)
            return ResultadoAsignacionTec.Error;

        var resultado = await mediator.Send(new AsignarTrabajadoresContratoAccesoCommand(contratoAccesoId, centroId, trabajadorIds), ct);
        if (resultado.EsExitoso)
            return ResultadoAsignacionTec.Hecho;
        var codigo = resultado.Error.Codigo;
        return CodigosSinPermiso.Contains(codigo) ? ResultadoAsignacionTec.SinPermiso
            : codigo == DecisionesTenantTecErrores.LimiteAlcanzado(deSubcontratista: false).Codigo ? ResultadoAsignacionTec.LimiteDeLaEmpresa
            : codigo == DecisionesTenantTecErrores.LimiteAlcanzado(deSubcontratista: true).Codigo ? ResultadoAsignacionTec.LimiteDeLaSubcontratista
            : ResultadoAsignacionTec.Error;
    }

    public async Task<bool> PuedeRetirarAsync(CancellationToken ct = default) =>
        (await mediator.Send(new ObtenerQuienLeeQuery(), ct))?.TieneCuentaPropiaAdministradora == true;

    public async Task<RespuestaRetiradaTec> RetirarAsync(AsignacionTec fila, CancellationToken ct = default)
    {
        var estadoVisto = fila.Rechazada ? EstadoAsignacionTrabajadorContrato.Rechazada
            : fila.Confirmada ? EstadoAsignacionTrabajadorContrato.Confirmada
            : EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar;
        var resultado = await mediator.Send(new RetirarTrabajadorContratoAccesoCommand(fila.AsignacionId, estadoVisto), ct);
        if (resultado.EsExitoso)
            return new RespuestaRetiradaTec(ResultadoRetiradaTec.Hecho);

        var error = resultado.Error;
        if (error.Codigo == DecisionesTenantTecErrores.AsignacionNoEncontrada.Codigo)
            return new RespuestaRetiradaTec(ResultadoRetiradaTec.NoEncontrada);
        if (error.Codigo == RetirarTrabajadorContratoAccesoCommand.EstadoCambiado.Codigo)
            return new RespuestaRetiradaTec(ResultadoRetiradaTec.EstadoCambiado);
        if (error.Codigo == DecisionesTenantTecErrores.YaRetirada.Codigo)
            return new RespuestaRetiradaTec(ResultadoRetiradaTec.YaRetirada);
        if (CodigosSinAutoridadParaRetirar.Contains(error.Codigo))
            return new RespuestaRetiradaTec(ResultadoRetiradaTec.SinAutoridad);

        return new RespuestaRetiradaTec(ResultadoRetiradaTec.Fallo, MotivoQueSeEnsena(error));
    }

    /// <summary>
    /// Códigos de los behaviors (antes del handler) que la pantalla sabe explicar, cada uno con su recurso en los dos idiomas. El
    /// código es el contrato: nunca se enseña el <see cref="Error.Mensaje"/> del servidor, que está escrito en castellano, puede
    /// nombrar mecanismos internos (p. ej. <c>Autorizacion.BreakGlassSinCaminoDeEscritura</c>) y no sigue el idioma de la persona.
    /// Cualquier otro código (también un <c>Autorizacion.*</c> nuevo) cae al texto genérico hasta que se le dé su recurso.
    /// </summary>
    private static readonly Dictionary<string, string> RecursoDelMotivo = new(StringComparer.Ordinal)
    {
        ["Autorizacion.SoloLectura"] = "RaMotivoSoloConsulta",
        ["Autorizacion.SesionPrivilegiadaSoloLectura"] = "RaMotivoSesionSoloConsulta",
        [AutorizacionInboundErrores.SinCapacidad.Codigo] = "RaMotivoSinPermiso",
        // Es el valor de GuardaPestanaObsoletaBehavior<,>.CodigoError (genérica: no se puede citar la constante sin tipos).
        ["Contexto.SeleccionObsoleta"] = "RaMotivoSeleccionObsoleta",
        ["Tenant.Suspendido"] = "RaMotivoOrganizacionSuspendida",
        ["Comercial.Suspendido"] = "RaMotivoCuentaSuspendida",
        ["Comercial.SoloLectura"] = "RaMotivoImpagoSoloLectura",
    };

    private string? MotivoQueSeEnsena(Error error) =>
        RecursoDelMotivo.TryGetValue(error.Codigo, out var recurso) ? textos[recurso].Value : null;
}
