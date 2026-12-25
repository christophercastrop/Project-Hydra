using CaeManager.Domain.Documentos;

namespace CaeManager.Application.Common;

/// <summary>
/// Política de retención de datos personales, configurable fuera del código
/// (Project-Hydra-Negocio/tecnico/RGPD-TRATAMIENTO-DATOS.md § 5).
///
/// Está en configuración y no fijada en el código a propósito: los plazos son
/// una decisión legal, sujeta a revisión por un asesor y a cambios
/// normativos, y no debería hacer falta un despliegue para ajustarlos. El
/// código aporta el mecanismo; los valores los pone quien responde de ellos.
///
/// <b>Apagado por defecto.</b> Mismo patrón que <c>Backups:Activo</c> y
/// <c>DataProtection:Kms:Activo</c>: una purga que se active sola tras un
/// despliegue es la clase de accidente que no tiene vuelta atrás.
/// </summary>
public class RetencionDatosOptions
{
    public const string SeccionConfiguracion = "RetencionDatos";

    /// <summary>
    /// Con false —el valor por defecto— nada se purga ni se anonimiza; el
    /// mecanismo puede calcular y listar qué sería purgable, que es lo que
    /// permite revisarlo antes de encenderlo.
    /// </summary>
    public bool Activa { get; set; }

    /// <summary>
    /// "Política de retención aprobada y efectiva" en el sentido de DEC-35:
    /// hoy equivale a <see cref="Activa"/>, porque los plazos (el de Documentos,
    /// por Tenant propietario y por tipo en la base desde la decisión del
    /// 2026-11-18, y <see cref="AniosRetencionTrabajadores"/>) ya llevan siempre
    /// un valor decidido, activos o no — no hacen falta más condiciones para considerar la
    /// política "efectiva". Nombre canónico para leer en el barrido
    /// automático (<c>RetencionHostedService</c>) y en el panel de
    /// Automatizaciones, en vez de repetir la pregunta "¿activa Y con qué?"
    /// en cada sitio que la necesite.
    /// </summary>
    public bool PoliticaAprobadaYEfectiva => Activa;

    /// <summary>
    /// Desde qué evento cuenta el plazo. Hoy no lo lee nadie: la purga de Documentos aplica siempre
    /// <see cref="CriterioInicioRetencion.EventoMasTemprano"/> (R3 de la decisión del 2026-11-18, ver
    /// <c>CriterioPurgaDocumentos</c>), y el plazo de Documentos ya no está en estas opciones sino por Tenant
    /// propietario y por tipo de documento (<c>PlazoRetencionDocumentos</c>). El valor por defecto —el evento más
    /// temprano— lo decidió el propietario del producto: un documento subido
    /// el último día de su vigencia hay que conservarlo su plazo desde ahí, y
    /// contar desde la emisión haría que dos documentos idénticos se purgaran
    /// en momentos distintos según cuándo se subieron.
    /// </summary>
    public CriterioInicioRetencion CriterioInicio { get; set; } = CriterioInicioRetencion.EventoMasTemprano;

    /// <summary>
    /// Plazo para Trabajadores dados de baja y su información asociada. Cinco
    /// años contados <b>desde el cese</b>, decidido por el propietario del
    /// producto (2026-07-31) y configurable como el resto. Hay cese cuando el
    /// Trabajador consta de baja en su Empresa o está en la papelera y no le
    /// queda ninguna Asignación activa; terminar todas las Asignaciones no lo es.
    ///
    /// A diferencia del Documento, aquí no se elige el evento más temprano:
    /// cuenta la más tardía entre las fechas del cese y el fin de su última
    /// Visita no cancelada (<c>CriterioPurgaTrabajadores</c>), así que <see cref="CriterioInicio"/> no aplica.
    ///
    /// Null desactiva la purga de trabajadores sin tocar la de documentos —
    /// útil si la revisión legal pide separar ambos plazos, dado que esta
    /// categoría incluye datos de salud.
    /// </summary>
    public int? AniosRetencionTrabajadores { get; set; } = 5;

    /// <summary>
    /// El plazo de Trabajadores que se aplica: <see cref="AniosRetencionTrabajadores"/> si es de un año o más. Un cero o un
    /// negativo no es un plazo y se trata como null: haría purgable a cualquiera desde el día de su cese.
    /// </summary>
    public int? PlazoDeTrabajadores => AniosRetencionTrabajadores is > 0 ? AniosRetencionTrabajadores : null;

    /// <summary>
    /// Enciende el borrado real de los registros de auditoría con más de 5 años
    /// (<c>PurgaRegistrosCaducados</c>). Con false —el valor por defecto— la pasada diaria
    /// solo cuenta lo que borraría. Es independiente de <see cref="Activa"/>: aquel gobierna
    /// las propuestas que autoriza una persona; este, una purga sin paso humano. El plazo no
    /// está aquí sino dentro de la función de base de datos: el runtime no puede adelantarlo.
    /// </summary>
    public bool PurgaRegistrosActiva { get; set; }
}
