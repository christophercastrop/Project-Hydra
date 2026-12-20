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
    public static readonly Error NoDisponible = Error.Crear(
        "ConsentimientoLectura.NoDisponible", "La autorización única todavía no está disponible.");

    public static readonly Error TextoCambiado = Error.Crear(
        "ConsentimientoLectura.TextoCambiado", "El texto ha cambiado. Vuelve a leerlo antes de dar permiso.");

    public static readonly Error YaDado = Error.Crear(
        "ConsentimientoLectura.YaDado",
        "Ya has autorizado la lectura de tus documentos: para volver a autorizarla, retira antes la autorización vigente.");

    /// <summary>La ventana del primer acceso llegó tarde: la organización ya respondió a esa versión del texto.</summary>
    public static readonly Error YaDecidido = Error.Crear(
        "ConsentimientoLectura.YaDecidido",
        "Tu organización ya respondió a esta autorización. Puedes cambiarla en «Quién lee mis documentos».");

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
    /// Dos peticiones a la vez sobre la misma fila, en los Commands de B-09b que no son los dos cierres de abajo (dar el
    /// consentimiento, revocar a un Tenant TCE, decidir el par, asignar y retirar Trabajadores): la segunda choca con el
    /// índice único filtrado
    /// (<c>IX_ConsentimientosLectura_UnoSinRevocarPorTenant</c>, <c>IX_RevocacionesLecturaTce_UnaVigentePorPar</c>), con
    /// un disparador (<c>check_violation</c>) o con el token de concurrencia. Mismo criterio que
    /// <c>GenerarRespuestaSugeridaCommandHandler.EsConflictoConOtraGeneracion</c>; quien lo atrapa descarta los cambios
    /// pendientes y responde el error de negocio que habría dado la comprobación previa. Los cierres usan
    /// <see cref="EsCierreYaHecho"/>.
    /// </summary>
    /// <remarks>
    /// Límite conocido: cualquier 23514 cuenta como carrera, también el de un CHECK con nombre. Hoy ninguno se alcanza,
    /// porque las comprobaciones previas de los Commands que lo usan los evitan; distinguirlos pide el nombre de la
    /// restricción, que Application no ve (no depende de Npgsql). Quien reutilice esto con otra tabla debe comprobarlo antes.
    /// </remarks>
    public static bool EsCarrera(DbUpdateException excepcion) =>
        excepcion is DbUpdateConcurrencyException
        || excepcion.InnerException is DbException { SqlState: ViolacionDeUnicidad or ViolacionDeCheck };

    /// <summary>
    /// Otra petición cerró la fila vista entre la lectura y el guardado de este cierre (revocar el consentimiento o
    /// restablecer una revocación; E03, E13). Solo dos formas: el UPDATE no encuentra la fila
    /// (<see cref="DbUpdateConcurrencyException"/>) o la encuentra ya cerrada y los disparadores
    /// <c>consentimiento_lectura_inmutable</c> y <c>revocacion_lectura_tce_inmutable</c> la paran con
    /// <c>check_violation</c> (23514). Quien lo atrapa responde <see cref="DecisionCambiada"/>.
    /// </summary>
    /// <remarks>
    /// Sin 23505: cerrar una fila solo la saca de su índice único filtrado, así que una violación de unicidad aquí no es
    /// esta carrera y se propaga. El 23514 no distingue el disparador de los CHECK con nombre de esas tablas, porque
    /// Application no ve el nombre de la restricción (no depende de Npgsql); ninguno de esos CHECK se alcanza desde el
    /// dominio (el cierre pone autor y fecha juntos y rechaza antes una fecha anterior al alta), y la otra rama del
    /// disparador (cambiar lo que se aceptó o revocó) no la escribe ningún método del dominio.
    /// </remarks>
    public static bool EsCierreYaHecho(DbUpdateException excepcion) =>
        excepcion is DbUpdateConcurrencyException
        || excepcion.InnerException is DbException { SqlState: ViolacionDeCheck };
}
