namespace CaeManager.Application.Common;

/// <summary>
/// Deja rastro en la auditoría de cada lectura efectiva de un dato de credencial
/// cifrado en reposo (usuario o contraseña de una plataforma externa):
/// Project-Hydra-Negocio/tecnico/ARCHITECTURE.md § Datos sensibles y decisión del propietario del 2026-09-23
/// (P1, opción D) — «auditar cada lectura sin registrar secretos, separando
/// Actor real, Usuario simulado, Tenant propietario y objeto leído».
///
/// <para>
/// Lo llaman los handlers de las Queries marcadas con
/// <see cref="IConsultaDeSecretosDeTenant"/> o <see cref="IConsultaDeDatosDeCredencial"/>,
/// <b>solo cuando hay algo que devolver</b> y <b>antes de devolverlo</b>: si el
/// registro no se puede guardar, la excepción sube y el dato no se entrega
/// (fallo cerrado). Un test de arquitectura exige que todo handler de esas
/// Queries reciba este servicio.
/// </para>
///
/// <para>
/// También lo llama <c>ObtenerAdjuntoParaDescargaQuery</c>, con la misma regla:
/// un adjunto de correo no es una credencial, pero es contenido sin clasificar
/// que una persona se lleva, y no tiene otro rastro donde quedar. Igual
/// <c>ObtenerJustificanteCertificacionTgssParaDescargaQuery</c>, por el justificante
/// de una solicitud a la TGSS.
/// </para>
///
/// <para>
/// La fila va al Tenant activo —el Tenant propietario del dato, también en un
/// Context Workspace delegado— y lleva el actor dual de
/// <see cref="IActorAuditoria"/>: quien estaba realmente detrás del teclado y,
/// si hubiera impersonación, el usuario simulado. Hoy no la hay en este camino:
/// la impersonación es una Sesión Privilegiada y
/// <see cref="AutorizacionSecretosDeTenantBehavior{TRequest,TResponse}"/> deniega
/// antes estas consultas, y las descargas de adjuntos y de justificantes exigen rol efectivo; la separación queda por si eso cambia.
/// </para>
/// </summary>
public interface IRegistroAccesoDatoSensibleService
{
    /// <param name="entidadTipo">Nombre simple de la entidad que guarda el dato, igual que en el resto de la auditoría.</param>
    /// <param name="entidadId">Id de la fila leída, para que la lectura aparezca junto a sus altas y cambios.</param>
    /// <param name="cancellationToken">Cancelación.</param>
    Task RegistrarAsync(string entidadTipo, Guid entidadId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Como <see cref="RegistrarAsync"/>, cuando una misma fila guarda más de un dato sensible y la
    /// auditoría tiene que distinguir cuál se leyó (por ejemplo, listar el usuario de un acceso
    /// frente a revelar su contraseña). El nombre del dato va en <c>DatosDespues</c>
    /// (<c>{"DatoLeido":"…"}</c>); nunca su valor.
    /// </summary>
    /// <param name="datoLeido">Nombre de la propiedad leída, p. ej. <c>nameof(AccesoPlataformaCaeEmpresa.Usuario)</c>.</param>
    Task RegistrarLecturaAsync(string entidadTipo, Guid entidadId, string datoLeido, CancellationToken cancellationToken = default);
}
