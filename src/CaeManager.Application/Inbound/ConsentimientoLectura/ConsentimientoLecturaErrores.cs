using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Common;

namespace CaeManager.Application.Inbound.ConsentimientoLectura;

/// <summary>
/// Errores de negocio del consentimiento único de lectura documental y de la revocación por Tenant TCE (B-09b). La
/// autoridad no se repite aquí: es <see cref="AutorizacionLecturaAutoridad"/> (solo rol efectivo Administrador, B9-2,
/// «como ya exige el Command actual»), después de la capacidad ParticipanteTec de <c>IAutorizacionInbound</c>.
/// Los textos los ve el Administrador del Tenant TEC: sin jerga interna.
/// </summary>
public static class ConsentimientoLecturaErrores
{
    public static readonly Error YaDado = Error.Crear(
        "ConsentimientoLectura.YaDado",
        "Ya has autorizado la lectura de tus documentos: para volver a autorizarla, retira antes la autorización vigente.");

    public static readonly Error SinConsentimiento = Error.Crear(
        "ConsentimientoLectura.SinConsentimiento", "No hay ninguna autorización de lectura de tus documentos que retirar.");

    public static readonly Error LecturaYaRevocada = Error.Crear(
        "ConsentimientoLectura.LecturaYaRevocada", "Ya has revocado la lectura de tus documentos a este cliente.");

    public static readonly Error SinRevocacion = Error.Crear(
        "ConsentimientoLectura.SinRevocacion", "Este cliente no tiene la lectura de tus documentos revocada.");

    /// <summary>
    /// Un único error para «no existe», «no es contratista de nadie con este Tenant» y «es el propio Tenant»: no se revoca
    /// a un Tenant arbitrario, y la respuesta no dice nada que la lista de contratos vinculados no diga ya.
    /// </summary>
    public static readonly Error SinContratoVinculado = Error.Crear(
        "ConsentimientoLectura.SinContratoVinculado", "No tienes ningún contrato de acceso con este cliente.");

    public static Error Invalido(string mensaje) => Error.Crear("ConsentimientoLectura.Invalido", mensaje);
}
