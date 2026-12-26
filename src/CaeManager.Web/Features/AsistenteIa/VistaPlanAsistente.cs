using CaeManager.Application.AsistenteIa.Candidatos;
using CaeManager.Application.AsistenteIa.Edicion;
using CaeManager.Application.AsistenteIa.Queries.ProponerPlan;

namespace CaeManager.Web.Features.AsistenteIa;

public enum EstadoVistaPlan
{
    /// <summary>Esperando la confirmación de la persona (o bloqueado, si no es confirmable).</summary>
    Propuesto,

    /// <summary>La persona confirmó el plan (Enter); Vega lo ejecuta a continuación (<see cref="VistaPlanAsistente.Ejecucion"/>).</summary>
    Confirmado,

    Descartado,
}

/// <summary>
/// Lo que el panel sabe de un plan propuesto: el plan del motor, la Tarea del
/// asistente donde está guardado y los Tenants entre los que se puede cambiar el
/// destino. El Tenant de la <see cref="Cartera"/> es una coordenada de contexto,
/// nunca una autorización: el motor vuelve a comprobar que sea de la cartera.
/// </summary>
public sealed class VistaPlanAsistente
{
    public required string TextoOrden { get; init; }

    public required PlanPropuestoDto Plan { get; set; }

    /// <summary>Tarea del asistente que guarda el plan; null si no se pudo guardar.</summary>
    public Guid? TareaId { get; set; }

    /// <summary>Versión leída de la tarea. Sin ella no se puede confirmar ni descartar el plan manualmente.</summary>
    public Guid? Version { get; set; }

    public EstadoVistaPlan Estado { get; set; } = EstadoVistaPlan.Propuesto;

    public IReadOnlyList<TenantDeCarteraDto> Cartera { get; set; } = [];

    /// <summary>Por qué el plan no está guardado (y, por tanto, no se puede confirmar), si es el caso.</summary>
    public string? ErrorGuardado { get; set; }

    /// <summary>El control del Tenant en <see cref="Rechazos"/>; los demás llevan el nombre de su dato.</summary>
    public const string ControlTenant = "tenant";

    private readonly Dictionary<string, int> _rechazos = new(StringComparer.Ordinal);

    /// <summary>
    /// Cambios de un control que no han entrado en el plan. Es la clave de ese control: se vuelve a crear con lo que
    /// el plan sigue teniendo, porque lo que se ve tiene que ser lo que se ejecutaría. Va por control para no
    /// recrear los demás.
    /// </summary>
    public int Rechazos(string control) => _rechazos.GetValueOrDefault(control);

    public void Rechazar(string control) => _rechazos[control] = Rechazos(control) + 1;

    /// <summary>
    /// Llegó un cambio con otra operación en curso y no se ha aplicado. Va aparte de <see cref="ErrorGuardado"/>, que
    /// la operación en curso vacía o sustituye al terminar.
    /// </summary>
    public bool CambioSinAplicar { get; private set; }

    /// <summary>El cambio de <paramref name="control"/> no se aplica: el control vuelve a lo que tiene el plan y se avisa.</summary>
    public void DescartarCambio(string control)
    {
        Rechazar(control);
        CambioSinAplicar = true;
    }

    /// <summary>
    /// Hay una operación sobre el plan sin terminar. Vive en la vista y no en el componente porque el panel y la
    /// pantalla completa enseñan el mismo plan: mientras una lo cambia, lo confirma o lo ejecuta, la otra espera.
    /// </summary>
    public bool OperacionEnCurso { get; private set; }

    /// <summary>
    /// Empieza una operación sobre el plan, que solo admite una a la vez y solo en el estado que la operación pide: un
    /// plan confirmado conserva el Tenant y los datos con los que se ejecuta. El aviso de la anterior deja de valer.
    /// </summary>
    /// <returns>false si no puede empezar: quien llama no toca el plan ni manda nada.</returns>
    public bool EmpezarOperacion(EstadoVistaPlan estadoRequerido)
    {
        if (OperacionEnCurso || Estado != estadoRequerido) return false;

        OperacionEnCurso = true;
        CambioSinAplicar = false;
        return true;
    }

    public void TerminarOperacion() => OperacionEnCurso = false;

    /// <summary>
    /// Confirmar ya recibió el foco una vez. Vive en la vista (en el hilo) y no en el componente:
    /// al volver a montar el panel, un plan viejo no roba el foco a la pantalla.
    /// </summary>
    public bool FocoDado { get; set; }

    public bool PuedeConfirmar =>
        Estado == EstadoVistaPlan.Propuesto && Plan.Confirmable && TareaId is not null && Version is not null;

    public bool PuedeDescartar =>
        Estado == EstadoVistaPlan.Propuesto && TareaId is not null && Version is not null;

    /// <summary>El Tenant efectivo de la pantalla cuando se pintó el plan: el único donde Vega ejecuta.</summary>
    public Guid? TenantPantalla { get; set; }

    /// <summary>Las opciones de la cartera para completar el plan a mano; null si no se pueden ofrecer aquí.</summary>
    public OpcionesPlanAsistenteDto? Opciones { get; set; }

    /// <summary>Los valores del plan tal como están ahora (lo que eligió Vega y lo que completó la persona).</summary>
    public Dictionary<string, ValorDatoPlanDto> Valores { get; } = new(StringComparer.Ordinal);

    /// <summary>Por qué el plan no se puede completar aquí, si es el caso (p. ej. sin Empresa gestionada abierta).</summary>
    public string? AvisoEdicion { get; set; }

    /// <summary>El resultado de ejecutar el plan confirmado; null mientras no se haya ejecutado.</summary>
    public EjecucionPlanAsistenteDto? Ejecucion { get; set; }

    /// <summary>
    /// Los datos se completan a mano: la orden la ejecuta Vega, el destino es el Tenant de la
    /// pantalla y hay opciones de la cartera en él. Un destino por elegir, mezclado o
    /// distinto de la pantalla se resuelve antes con el selector de Tenant.
    /// </summary>
    public bool Editable =>
        Estado == EstadoVistaPlan.Propuesto && TareaId is not null && Version is not null
        && Opciones?.Tenant is not null && Plan.Ejecutable
        && Plan.Destino is { Situacion: SituacionTenantDestino.Unico } && Plan.DestinoEsLaPantalla;
}
