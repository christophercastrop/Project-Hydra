using System.Data.Common;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Common;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ConsentimientoLectura;

/// <summary>
/// Errores de negocio del consentimiento único de lectura documental y de la revocación por Tenant TCE (B-09b). La
/// autoridad no se repite aquí: es <see cref="AutorizacionLecturaAutoridad"/> (rol efectivo Administrador y, además, una
/// cuenta Administrador del propio Tenant TEC: B9-2, Chris, 2026-12-03), después de la capacidad ParticipanteTec de
/// <c>IAutorizacionInbound</c>.
/// Los textos los ve el Administrador del Tenant TEC: sin jerga interna. Deuda terminológica: «cliente» a secas es aquí
/// el Tenant TCE lector (el Cliente empresarial de la Relación Empresarial); la Web traduce estos códigos con sus textos.
/// </summary>
public static class ConsentimientoLecturaErrores
{
    public static readonly Error YaDado = Error.Crear(
        "ConsentimientoLectura.YaDado",
        "Ya has autorizado la lectura de tus documentos: para volver a autorizarla, retira antes la autorización vigente.");

    public static readonly Error SinConsentimiento = Error.Crear(
        "ConsentimientoLectura.SinConsentimiento", "No hay ninguna autorización de lectura de tus documentos que retirar.");

    public static readonly Error DecisionCambiada = Error.Crear(
        "ConsentimientoLectura.DecisionCambiada", "La decisión de lectura ha cambiado. Revisa la decisión vigente antes de continuar.");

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

    private const string ViolacionDeUnicidad = "23505";
    private const string ViolacionDeCheck = "23514";

    /// <summary>
    /// Dos peticiones a la vez sobre la misma fila: la segunda choca con el índice único filtrado
    /// (<c>IX_ConsentimientosLectura_UnoSinRevocarPorTenant</c>, <c>IX_RevocacionesLecturaTce_UnaVigentePorPar</c>), con
    /// el disparador que no deja cerrar dos veces (<c>check_violation</c>) o con el token de concurrencia. Mismo criterio
    /// que <c>GenerarRespuestaSugeridaCommandHandler.EsConflictoConOtraGeneracion</c>; quien lo atrapa descarta los
    /// cambios pendientes y responde el error de negocio que habría dado la comprobación previa.
    /// </summary>
    /// <remarks>
    /// Límite conocido: cualquier 23514 cuenta como carrera, también el de un CHECK con nombre. Hoy ninguno se alcanza,
    /// porque las comprobaciones previas de los cuatro Commands los evitan; distinguirlos pide el nombre de la restricción,
    /// que Application no ve (no depende de Npgsql). Quien reutilice esto con otra tabla debe comprobarlo antes.
    /// </remarks>
    public static bool EsCarrera(DbUpdateException excepcion) =>
        excepcion is DbUpdateConcurrencyException
        || excepcion.InnerException is DbException { SqlState: ViolacionDeUnicidad or ViolacionDeCheck };
}
