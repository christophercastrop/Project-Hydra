using CaeManager.Domain.Common;

namespace CaeManager.Application.Inbound.ContratosAcceso;

/// <summary>Errores comunes de las escrituras sobre un contrato de acceso.</summary>
public static class ContratoAccesoErrores
{
    /// <summary>Un único error para «no existe» y «no lo ves»: la respuesta no sirve de oráculo de qué contratos hay.</summary>
    public static Error NoEncontrado =>
        Error.Crear("ContratoAcceso.NoEncontrado", "El contrato de acceso no existe o no tienes acceso.");

    internal static Error CentroNoEncontrado =>
        Error.Crear("ContratoAcceso.CentroNoEncontrado", "No encontramos el Centro de trabajo o la Empresa contratista seleccionados.");

    /// <summary>La Empresa contratista ya tiene otro contrato en vigor en el Centro: sin nombre no se distinguen.</summary>
    public static Error NombreObligatorio =>
        Error.Crear("ContratoAcceso.NombreObligatorio",
            "Esta Empresa contratista ya tiene un contrato en vigor en este Centro. Escribe un nombre para distinguirlo.");

    public static Error NombreDemasiadoLargo =>
        Error.Crear("ContratoAcceso.NombreDemasiadoLargo",
            $"El nombre del contrato admite como mucho {Domain.Inbound.ContratosAcceso.ContratoAcceso.LongitudMaximaNombre} caracteres.");

    public static Error GeneralNoEncontrado =>
        Error.Crear("ContratoAcceso.GeneralNoEncontrado", "Este Centro ya no tiene ese contrato general en vigor. Vuelve a elegir.");

    public static Error GeneralYaExiste =>
        Error.Crear("ContratoAcceso.GeneralYaExiste", "Este Centro ya tiene un contrato general en esas fechas.");

    public static Error EmpresaYaEnGeneral =>
        Error.Crear("ContratoAcceso.EmpresaYaEnGeneral", "Esta Empresa contratista ya está en el contrato general de este Centro.");

    // B-06: el contacto de la Empresa contratista es obligatorio en el alta (DECISION_LOG 2026-11-13).
    public static Error ContactoNombreObligatorio =>
        Error.Crear("ContratoAcceso.ContactoNombreObligatorio", "Indica el nombre y apellidos del contacto de la Empresa contratista.");

    public static Error ContactoCorreoObligatorio =>
        Error.Crear("ContratoAcceso.ContactoCorreoObligatorio", "Indica el correo del contacto de la Empresa contratista.");

    public static Error ContactoNombreDemasiadoLargo =>
        Error.Crear("ContratoAcceso.ContactoNombreDemasiadoLargo",
            "El nombre del contacto de la Empresa contratista admite como mucho 200 caracteres.");

    public static Error ContactoCorreoDemasiadoLargo =>
        Error.Crear("ContratoAcceso.ContactoCorreoDemasiadoLargo",
            "El correo del contacto de la Empresa contratista admite como mucho 254 caracteres.");

    public static Error ContactoCorreoNoValido =>
        Error.Crear("ContratoAcceso.ContactoCorreoNoValido", "Introduce un correo electrónico válido.");

    public static Error NotasNoVisibles =>
        Error.Crear("ContratoAcceso.NotasNoVisibles", "No puedes modificar las notas del contrato porque no puedes verlas.");

    /// <summary>Sin la versión vista no se puede comprobar si el contrato cambió.</summary>
    public static Error VersionRequerida =>
        Error.Crear("ContratoAcceso.VersionRequerida", "No se pudo completar la acción. Inténtalo de nuevo.");

    /// <summary>
    /// El nuevo fin deja fuera una Participación activa con alta posterior (B-1). La ficha identifica la Participación
    /// solo con los datos que ya puede leer. El error no transporta identificadores ni nombres.
    /// </summary>
    public static Error FinAnteriorAUnaParticipacion =>
        Error.Crear("ContratoAcceso.FechaFinInvalida", "No se pudo completar la acción. Inténtalo de nuevo.");

    /// <summary>El historial de vigencia registra quién cambió el fin: sin usuario no se escribe.</summary>
    public static Error SinUsuario =>
        Error.Crear("ContratoAcceso.SinUsuario", "No se puede identificar al usuario que hace el cambio.");

    /// <summary>
    /// La escritura no cambia nada: se rechaza para que toda acción aceptada deje su fila de auditoría (sin cambio, EF no
    /// actualiza la fila y el interceptor no escribe ninguna).
    /// </summary>
    public static Error SinCambios =>
        Error.Crear("ContratoAcceso.SinCambios", "El contrato de acceso ya tiene esas condiciones.");

    /// <summary>La transición no la admite el estado del contrato (ver <c>EstadoContratoAcceso</c>).</summary>
    public static Error TransicionNoPermitida(string mensaje) =>
        Error.Crear("ContratoAcceso.TransicionNoPermitida", mensaje);
}
