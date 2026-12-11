using CaeManager.Domain.Common;

namespace CaeManager.Application.Common;

/// <summary>
/// Criterios de papel para los comandos y las puertas de acceso por servicio (DN-21 del mapa de flujos de Inbound, B-02b
/// y O-1 (b)). Para un comando que no es <see cref="IComandoInbound"/> ni de autoservicio, <see cref="ObtenerRechazoDeComando"/>
/// aplica el mismo criterio que <see cref="AdmiteLoQueNoEsInbound"/>; para un <see cref="IComandoInbound"/> hace lo contrario:
/// rechaza el papel Outbound y <see cref="PapelActivo.SinPapel"/> y admite el Tenant de origen y el papel Inbound.
/// <see cref="AdmiteLoQueNoEsInbound"/> lo usan <c>AlcanceDatosService</c> para el alcance de
/// datos de Outbound y <c>PaginaDeOutboundPorPapelAuthorizationHandler</c> para las páginas y endpoints de Outbound.
/// El Núcleo y Facturación (<c>NucleoCerradoConPapelInboundAuthorizationHandler</c>,
/// O-1 (b)) no lo usan: se cierran solo con papel Inbound, y una operación que ya no autoriza la retira la revalidación del
/// cliente activo en la misma petición.
///
/// <para>
/// <see cref="AdmiteLoQueNoEsInbound"/> se niega con papel <see cref="PapelActivo.Inbound"/> y con una operación que ya no autoriza
/// (<see cref="PapelActivo.OperacionQueYaNoAutoriza"/>). Se admite el Tenant de origen, el papel
/// <see cref="PapelActivo.Outbound"/> y <see cref="PapelActivo.SinPapel"/>, que es la Sesión Privilegiada del Actor de
/// Plataforma TALVEG y la vía heredada (DelegacionTenant, que solo es de Outbound): para ellos deciden el rol y la
/// capacidad de la sesión, no el papel, igual que en la guarda de comandos.
/// </para>
///
/// <para>
/// <b>Para Outbound no basta con el papel</b> (decisión del 2026-11-18, «Inbound sin Outbound»): con el papel de Tenant de
/// origen, un Tenant cuyo Producto Contratado es solo Inbound no ve ni opera Outbound. Esa condición la añade
/// <see cref="ICriterioDeOutbound"/>, que es lo que debe consultar toda puerta de Outbound; este método solo es el papel.
/// Fuera de <see cref="ICriterioDeOutbound"/> lo llaman el alcance (que le añade el criterio de Outbound dentro de las
/// peticiones de Outbound) y tres puertas de presentación pendientes de decisión (páginas de Outbound, asistente y hub de
/// Configuración). <c>PeticionesDeOutboundTests</c> vigila que solo lo llamen las puertas conocidas.
/// </para>
/// </summary>
public static class CriterioDePapel
{
    /// <summary>
    /// Texto del rechazo de un comando de Valida fuera de un contexto de Valida. Lo reutiliza la puerta por producto de
    /// Inbound (<c>Inbound.Comercial.PuertaLineaInboundBehavior</c>) cuando el Tenant activo no tiene Valida contratado.
    /// </summary>
    public const string MensajeContextoNoEsDeValida = "Esta acción es de Valida y el contexto actual no es de Valida.";

    /// <summary>
    /// Rechazo por papel activo o vigencia de la Asignación de Operación. Lo consultan la guarda del pipeline y el endpoint
    /// de importación de Empresas contratistas de Inbound antes de analizar el XLSX.
    /// </summary>
    public static Error? ObtenerRechazoDeComando(PapelActivo papel, bool esInbound, bool esAutoservicio)
    {
        // La operación puede haber dejado de autorizar después de resolver el rol. El autoservicio escribe datos propios.
        if (papel == PapelActivo.OperacionQueYaNoAutoriza && !esAutoservicio)
            return Error.Crear(
                "Autorizacion.OperacionQueYaNoAutoriza",
                "La operación con la que trabajas en esta organización ya no está vigente. Vuelve a elegirla en el selector.");

        if (esInbound && papel is not (PapelActivo.TenantDeOrigen or PapelActivo.Inbound))
            return Error.Crear(
                "Autorizacion.ComandoInboundFueraDePapel",
                papel == PapelActivo.Outbound
                    ? "Esta acción es de Valida y estás trabajando en Acredita. Cambia a Valida en el selector."
                    : MensajeContextoNoEsDeValida);

        if (!esInbound && papel == PapelActivo.Inbound && !esAutoservicio)
            return Error.Crear(
                "Autorizacion.ComandoFueraDelPapelInbound",
                "Estás trabajando en Valida y esta acción no es de Valida. Cambia de papel en el selector.");

        return null;
    }

    /// <summary>
    /// ¿Abre este papel lo que no es de Inbound (páginas y alcance de Outbound, y los comandos que no son de Inbound, también
    /// los del Núcleo)? Las páginas y endpoints del Núcleo no lo usan (ver el resumen de la clase). Para Outbound, además, el
    /// Producto Contratado: <see cref="ICriterioDeOutbound.AdmiteOutboundAsync"/>.
    /// </summary>
    public static bool AdmiteLoQueNoEsInbound(PapelActivo papel) =>
        papel is not (PapelActivo.Inbound or PapelActivo.OperacionQueYaNoAutoriza);
}
