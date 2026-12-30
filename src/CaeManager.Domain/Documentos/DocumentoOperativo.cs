using System.Linq.Expressions;

namespace CaeManager.Domain.Documentos;

/// <summary>
/// Qué documentos están en uso y cuáles son historial. Un <see cref="Documento"/> es <b>operativo</b> si no
/// está eliminado y nadie lo ha sustituido (<see cref="Documento.SustituirPor"/>); el sustituido se conserva
/// —nunca se borra— pero deja de contar para cumplimiento, alertas, bloqueo y porcentajes, y no vuelve a ser
/// operativo (decisiones D5 y D8 del 2026-10-03).
///
/// <para>
/// Punto único de esa condición. EF no puede llamar a un método de dominio dentro de una consulta, así que se
/// expone como expresión con nombre: las superficies que recorren documentos sin un requisito delante (Alertas,
/// lista de Trabajadores, recuentos) la aplican con <c>.Where(DocumentoOperativo.Expresion)</c> en vez de
/// escribir <c>SustituidoEnUtc == null</c> a mano; <c>ReglasDeNegocioSinCopiasTests</c> vigila que la
/// comparación no reaparezca fuera de aquí.
/// </para>
///
/// <para>
/// Una consulta de operativos da solo los generales. Un documento específico (<see cref="Documento.Destinatario"/>) se hizo para un
/// Tenant TCE: no acredita, no se reclama ni sale hacia nadie más. Quien enseña o procesa también los específicos lo pide por su
/// nombre, con <see cref="OperativosConEspecificos"/>. <see cref="Es"/> no mira el destinatario: pregunta por un documento
/// concreto, y uno específico también se renueva, se firma y se corrige.
/// </para>
///
/// <para>
/// Incluye <c>!EstaEliminado</c> aunque el filtro global de <c>CaeManagerDbContext</c> ya excluya los
/// eliminados: una consulta con <c>IgnoreQueryFilters</c> (que el filtro del Tenant también apaga) no debe
/// contar un eliminado como operativo por haberse olvidado de esa mitad.
/// </para>
/// </summary>
public static class DocumentoOperativo
{
    /// <summary>Los operativos generales: los que cuentan y pueden salir hacia cualquier Cliente empresarial.</summary>
    public static readonly Expression<Func<Documento, bool>> Expresion = CrearExpresion(incluirEspecificos: false);

    private static readonly Expression<Func<Documento, bool>> DeCualquierDestinatario = CrearExpresion(incluirEspecificos: true);

    private static Expression<Func<Documento, bool>> CrearExpresion(bool incluirEspecificos) =>
        d => !d.EstaEliminado && d.SustituidoEnUtc == null && (incluirEspecificos ||
            (d.DestinatarioTenantTceId == null && d.DestinatarioCentroTceId == null));

    private static readonly Func<Documento, bool> Compilada = DeCualquierDestinatario.Compile();

    /// <summary>
    /// Un adjunto sin destinatario explícito no puede convertirse en general si hay un específico en uso
    /// del mismo tipo y sujeto. La consulta solo permite comprobar la existencia, sin exponer el original.
    /// </summary>
    public static IQueryable<bool> ConflictosDeDestino(this IQueryable<Documento> documentos,
        Guid tipoDocumentoId, Guid? trabajadorId, Guid? empresaId) =>
        documentos.Where(DeCualquierDestinatario)
            .Where(d => d.TipoDocumentoId == tipoDocumentoId
                && (d.DestinatarioTenantTceId != null || d.DestinatarioCentroTceId != null)
                && ((trabajadorId != null && d.TrabajadorId == trabajadorId)
                    || (empresaId != null && d.EmpresaId == empresaId)))
            .Select(d => true);

    /// <summary>Si un documento ya cargado está en uso, sea general o específico.</summary>
    public static bool Es(Documento documento)
    {
        ArgumentNullException.ThrowIfNull(documento);
        return Compilada(documento);
    }

    /// <summary>
    /// Solo los documentos operativos generales de una consulta: <c>documentosContext.Documentos.Operativos()</c>. Es
    /// <c>Where(Expresion)</c> con nombre, para que la fuente de documentos de un lector diga a primera vista
    /// que el historial no cuenta. Todo lector que decide estado, alertas, bloqueo, faltantes o cifras la usa;
    /// <c>ReglasDeNegocioSinCopiasTests</c> inventaría los lectores de <c>.Documentos</c> y exige esto o una
    /// excepción declarada con su motivo.
    /// <para>
    /// Solo en la cadena principal de una consulta. Dentro de una subconsulta correlacionada (una proyección que
    /// consulta <c>Documentos</c> por cada fila: <c>PeorFecha</c> de las listas) EF no traduce la extensión —lanza
    /// «LINQ expression could not be translated»—: allí se escribe <c>.Where(DocumentoOperativo.Expresion)</c>, que es
    /// lo mismo y que el ratchet también acepta.
    /// </para>
    /// </summary>
    public static IQueryable<Documento> Operativos(this IQueryable<Documento> documentos) =>
        documentos.Where(Expresion);

    /// <summary>Originales del Tenant propietario para los contratos autorizados por X-2.
    /// La proyección de cada fila vuelve a acotar por su propio contrato antes de valorar.</summary>
    public static IQueryable<Documento> DeContratosInbound(this IQueryable<Documento> versiones,
        Guid[] tenants, Guid[] centros, bool incluirHistorial)
    {
        var originales = incluirHistorial ? versiones : versiones.Where(DeCualquierDestinatario);
        return originales.Where(d =>
            (d.DestinatarioTenantTceId == null && d.DestinatarioCentroTceId == null)
            || (d.DestinatarioTenantTceId != null && tenants.Contains(d.DestinatarioTenantTceId.Value)
                && (d.DestinatarioCentroTceId == null || centros.Contains(d.DestinatarioCentroTceId.Value))));
    }

    /// <summary>Una sustitución solo puede afectar al destinatario exacto de la subida.</summary>
    public static IQueryable<Documento> ParaSustitucionInbound(this IQueryable<Documento> versiones,
        DestinatarioDocumento? destinatario)
    {
        var tenant = destinatario?.TenantTceId;
        var centro = destinatario?.CentroId;
        return versiones.Where(DeCualquierDestinatario)
            .Where(d => d.DestinatarioTenantTceId == tenant && d.DestinatarioCentroTceId == centro);
    }

    /// <summary>
    /// Los operativos, también los específicos si <paramref name="incluirlos"/>. Para las pantallas del Tenant propietario que listan lo
    /// suyo, con lo que diga el alcance de quien mira (el rol Cliente no los ve), y para los procesos que buscan un documento por su Id.
    /// Nada que cuente cumplimiento, reclame, acredite o entregue documentos a un tercero la usa: <c>ReglasDeNegocioSinCopiasTests</c>
    /// tiene la lista de quién puede.
    /// </summary>
    public static IQueryable<Documento> OperativosConEspecificos(this IQueryable<Documento> documentos, bool incluirlos) =>
        documentos.Where(incluirlos ? DeCualquierDestinatario : Expresion);
}
