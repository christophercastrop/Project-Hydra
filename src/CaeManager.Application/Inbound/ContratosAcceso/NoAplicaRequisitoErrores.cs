using CaeManager.Domain.Common;

namespace CaeManager.Application.Inbound.ContratosAcceso;

/// <summary>Errores de marcar y editar un «No aplica» sobre un requisito de un contrato de acceso (B-16).</summary>
public static class NoAplicaRequisitoErrores
{
    /// <summary>Un único error para «no existe» y «no lo ves», como <see cref="ContratoAccesoErrores.NoEncontrado"/>.</summary>
    public static Error NoEncontrado =>
        Error.Crear("NoAplicaRequisito.NoEncontrado", "El «No aplica» no existe o no tienes acceso.");

    public static Error DiaCambiado =>
        Error.Crear("NoAplicaRequisito.DiaCambiado", "Ha cambiado el día. Revisa la fecha de inicio antes de guardar.");

    public static Error RequisitoNoEncontrado =>
        Error.Crear("NoAplicaRequisito.RequisitoNoEncontrado", "El requisito no existe.");

    public static Error RespaldoNoEncontrado =>
        Error.Crear("NoAplicaRequisito.RespaldoNoEncontrado", "El documento de respaldo no existe.");

    public static Error TrabajadorNoAsignado =>
        Error.Crear("NoAplicaRequisito.TrabajadorNoAsignado", "No se ha podido confirmar la asignación del Trabajador al contrato.");

    /// <summary>Q12: ya hay un «No aplica» vigente sobre ese requisito y ese sujeto en el contrato.</summary>
    public static Error Duplicado =>
        Error.Crear("NoAplicaRequisito.Duplicado", "Ya hay un «No aplica» vigente sobre este requisito para el mismo destinatario.");

    /// <summary>En un contrato Finalizado, Cancelado o Rechazado (estado efectivo) no se marca ni se edita un «No aplica».</summary>
    public static Error ContratoCerrado =>
        Error.Crear("NoAplicaRequisito.ContratoCerrado", "El contrato de acceso está cerrado y sus «No aplica» ya no se cambian.");

    public static Error SinUsuario =>
        Error.Crear("NoAplicaRequisito.SinUsuario", "No se puede identificar al usuario que marca el «No aplica».");

    /// <summary>El código de <see cref="NoPermitido"/>, que lleva el mensaje de la regla: la pantalla traduce por código, no por mensaje.</summary>
    public const string CodigoNoPermitido = "NoAplicaRequisito.NoPermitido";

    /// <summary>La regla de dominio lo rechaza (N1, requisito retirado, sujeto en un requisito de Empresa, vencido, vigencia).</summary>
    public static Error NoPermitido(string mensaje) => Error.Crear(CodigoNoPermitido, mensaje);
}
