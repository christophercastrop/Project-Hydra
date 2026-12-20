using System.Collections.Immutable;

namespace CaeManager.Application.Inbound.ConsentimientoLectura;

/// <summary>AU-TEC, apartados 2 y 3. La aprobación del DPD y del abogado se revisa con cada versión (B9-1).</summary>
/// <remarks>
/// Cada redacción lleva su versión: la evidencia guardada solo dice cuál aceptó cada persona. La 0.2 cambia la condición de la
/// 0.1 (aceptar el primer contrato de acceso) por la que rige: confirmar a cada empresa cliente en un paso aparte. Un permiso
/// dado con otra versión la conserva y sigue vigente hasta que se quite; con ella no se puede responder de nuevo.
/// </remarks>
public sealed class TextoAutorizacionUnica
{
    public static TextoAutorizacionUnica Vigente { get; } = new("AU-TEC 0.2", aprobado: false);

    public ImmutableArray<string> PendientesParaAprobar { get; } =
    [
        "Revocar la autorización para todas las empresas desde «Quién lee mis documentos».",
        "Consultar qué documentos se han leído.",
        "Excluir a un Trabajador de la aportación automática por oposición y avisar a su Empresa.",
        "Mostrar al Tenant TCE el aviso de falta de autorización de reutilización.",
        "Enlazar la plantilla de información a los Trabajadores.",
        "Pedir una nueva aceptación si el texto cambia lo que se autoriza y mantener hasta entonces la versión aceptada.",
    ];

    private TextoAutorizacionUnica(string version, bool aprobado)
    {
        Version = version;
        Aprobado = aprobado;
    }

    public string Version { get; }
    public bool Aprobado { get; }

    public string Titulo { get; } = "Autorización única";
    public string Introduccion { get; } = "Cuando una empresa cliente te contrata a través de TALVEG, te pide documentos de tu empresa y de los trabajadores que envías a su centro. Con esta autorización no tendrás que subirlos otra vez: TALVEG aportará por ti los documentos vigentes que ya tienes en TALVEG a lo que te pida cada empresa cliente que hayas confirmado.";
    public ImmutableArray<string> Puntos { get; } =
    [
        "Sirve para las empresas clientes con contrato de acceso en TALVEG que tú confirmes, ahora o en el futuro.",
        "Dar este permiso no confirma a ninguna empresa cliente: ninguna recibe nada hasta que la confirmes en TALVEG, en un paso aparte.",
        "Solo recibe los documentos generales de tu empresa y los de los trabajadores que tú asignes a su contrato y a su centro. Nunca el resto de tu plantilla.",
        "La empresa cliente revisa y valida cada documento con sus propios criterios.",
        "Puedes quitar la autorización a una empresa cliente, o a todas, cuando quieras, en «Quién lee mis documentos».",
        "Si no la das, puedes seguir subiendo tus documentos a cada petición, uno a uno.",
    ];
    public string Aviso { get; } = "Tus trabajadores deben saber que sus documentos se comunican a las empresas clientes donde trabajan, y pueden oponerse a que se aporten de forma automática.";
    public string MasInformacion { get; } = "Más información";
    public string CasillaInicio { get; } = "Autorizo, en nombre de {0} y con facultades para ello, que TALVEG aporte automáticamente su documentación ya acreditada a las empresas clientes que haya confirmado y con las que tenga un contrato de acceso, en los términos de la ";
    public string Enlace { get; } = "información de la autorización única";
    public string CasillaFin { get; } = ", versión {0}.";
    public string Boton { get; } = "Dar permiso";
    public string Confirmacion { get; } = "Autorización guardada el {0}. Puedes revisarla o quitarla en «Quién lee mis documentos».";
    public string TituloInformacion { get; } = "Información de la autorización única";
    public ImmutableArray<string> Informacion { get; } =
    [
        "3.1. Quién autoriza. Autoriza tu empresa, {0}, CIF {1}, por medio de la persona que tiene el rol de Administrador del Tenant en TALVEG, que declara tener facultades para ello. Tu empresa es la responsable de los datos de sus trabajadores que sube a TALVEG. TALVEG los trata solo por su cuenta, como encargado, según el Acuerdo de encargo del tratamiento.",
        "3.2. Qué autorizas. Que, cuando asignes un trabajador a un contrato de acceso y a un centro de una empresa cliente, TALVEG aporte por ti a los requisitos de esa empresa cliente los documentos vigentes que ya constan en tu empresa en TALVEG, si corresponden al tipo de documento que pide. Lo mismo vale para los documentos generales de tu empresa. Los documentos se aportan como «Pendiente de validar». La empresa cliente los revisa y decide si los valida; esta autorización no traslada la validación que hizo otra empresa cliente.",
        "3.3. Para qué. Para que no tengas que subir otra vez documentación que ya tienes acreditada, y para que cada empresa cliente pueda cumplir su deber de coordinación con la misma documentación que tú ya aportaste a otras.",
        "3.4. Quién la recibe. Las empresas clientes con las que tu empresa tenga un contrato de acceso en TALVEG y que hayas confirmado, hoy y en el futuro. Una empresa cliente no recibe ningún documento hasta que la confirmes, y esta autorización no confirma a ninguna. Los contratos de acceso posteriores con esa misma empresa cliente solo quedan cubiertos mientras la mantengas confirmada y no le hayas quitado la autorización. En «Quién lee mis documentos» ves en todo momento qué empresas clientes reciben tus documentos y qué documentos han leído.",
        "3.5. Qué recibe. Solo:",
        "- los documentos generales de tu empresa que pida su contrato de acceso;",
        "- los documentos de los trabajadores que tú hayas asignado a su contrato de acceso y a su centro, y solo los que correspondan a sus requisitos.",
        "Nunca recibe los datos del resto de tu plantilla ni los de trabajadores que no hayas asignado a ese contrato y centro.",
        "3.6. Base jurídica. La comunicación de esta documentación a la empresa cliente responde a las obligaciones de coordinación de actividades empresariales: el artículo 24 de la Ley 31/1995, de Prevención de Riesgos Laborales, y el Real Decreto 171/2004, que obligan a las empresas que concurren en un mismo centro de trabajo a cooperar e informarse, y a la empresa titular o principal a pedir y vigilar esa información (art. 6.1.c RGPD). Que la aportación sea automática, en lugar de hacerla tú a mano en cada petición, responde al interés legítimo de tu empresa en no repetir la misma gestión (art. 6.1.f RGPD).",
        "3.7. Lo que no incluye. Esta autorización no da acceso a ninguna conexión por API ni a ninguna integración con otros sistemas. No autoriza que una empresa cliente vea tus documentos fuera de sus contratos de acceso. No activa la convalidación entre empresas clientes, que depende de la propia empresa cliente.",
        "3.8. Tus trabajadores. Tu empresa debe informar a sus trabajadores de que sus documentos de prevención se comunican a las empresas clientes en cuyos centros trabajan, y de que pueden aportarse de forma automática mediante TALVEG. Puedes usar la plantilla de información a trabajadores.",
        "3.9. Oposición de un trabajador. Un trabajador puede oponerse, por motivos relacionados con su situación particular, a que sus documentos se aporten de forma automática (art. 21 RGPD). Puede dirigirse a tu empresa o al correo de privacidad de TALVEG, privacidad@talveg.es. Con esta autorización indicas a TALVEG que, si recibe una oposición, excluya a ese trabajador de la aportación automática mientras se resuelve, y te avise. Desde entonces, sus documentos solo llegan a una empresa cliente si los subes tú a mano a su petición. La oposición no impide que tu empresa cumpla su deber legal de aportar la documentación que la empresa cliente exija.",
        "3.10. Quitar la autorización.",
        "- A una empresa cliente. En «Quién lee mis documentos», «Revocar» para esa empresa cliente. Desde ese momento TALVEG no le aporta ningún documento nuevo de forma automática. Puedes devolvérsela con «Autorizar».",
        "- A todas. En «Quién lee mis documentos», «Revocar la autorización única». Tiene el mismo efecto para todas las empresas clientes, también las futuras.",
        "- Efecto sobre lo ya aportado. Quitar la autorización no retira los documentos que la empresa cliente ya recibió: forman parte de su propio registro de coordinación y los conserva según sus obligaciones.",
        "- Quitar la autorización es tan fácil como darla y no tiene ningún coste.",
        "3.11. Si no autorizas. Puedes seguir trabajando con todas tus empresas clientes y subir tus documentos a cada petición, uno a uno. Solo pierdes la aportación automática. La empresa cliente verá «Sin autorización de reutilización» en tu ficha, sin ningún otro detalle.",
        "3.12. Registro. TALVEG guarda quién dio, quitó o devolvió la autorización, cuándo, para qué empresa cliente y qué versión de este texto se aceptó. Tu empresa puede pedir una copia.",
        "3.13. Cambios de este texto. Si TALVEG cambia esta información de forma que afecte a lo que autorizas, te pedirá que la aceptes de nuevo. Hasta entonces se aplica la versión que aceptaste.",
    ];
}

/// <summary>
/// Dónde se puede pedir y dar la autorización única mientras su texto sea provisional: en Development y en el despliegue de
/// staging, y siempre con la opción encendida. El servidor vuelve a leer las dos señales al guardar, aunque la ventana lleve
/// abierta desde antes del cambio.
/// </summary>
/// <remarks>
/// Staging y producción se ejecutan los dos como <c>Production</c>, así que el entorno no los distingue: lo hace
/// <see cref="ClaveDespliegue"/>, escrito literal en el Compose de cada uno, donde gana a lo que traiga su fichero de entorno.
/// Con «produccion», o con dos valores distintos a la vez, está siempre cerrada, aunque alguien copie la opción de staging o
/// arranque como Development. Sin identificador, o con otro, solo se abre en Development. Aprobar el texto no la abre: abrir
/// producción es un cambio expreso de esta regla (B9-1).
/// </remarks>
public sealed class DisponibilidadAutorizacionUnica(string entorno, Func<string?> leerOpcion, Func<string?> leerDespliegue)
{
    public const string Clave = "Inbound:AutorizacionUnica:Habilitada";
    public const string ClaveDespliegue = "Despliegue:Identificador";
    public const string DespliegueStaging = "staging";
    public const string DespliegueProduccion = "produccion";

    public bool Disponible =>
        string.Equals(leerOpcion(), "true", StringComparison.OrdinalIgnoreCase)
        && leerDespliegue() switch
        {
            DespliegueProduccion => false,
            DespliegueStaging => true,
            _ => string.Equals(entorno, "Development", StringComparison.OrdinalIgnoreCase),
        };
}
