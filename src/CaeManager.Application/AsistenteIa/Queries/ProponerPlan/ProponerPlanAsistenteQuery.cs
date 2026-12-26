using CaeManager.Application.AsistenteIa.Candidatos;
using CaeManager.Application.AsistenteIa.Decisiones;
using CaeManager.Application.AsistenteIa.Edicion;
using CaeManager.Application.AsistenteIa.Ordenes;
using CaeManager.Application.Common;
using CaeManager.Application.Cumplimiento;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.AsistenteIa;
using CaeManager.Domain.Common;
using MediatR;

namespace CaeManager.Application.AsistenteIa.Queries.ProponerPlan;

/// <summary>
/// Convierte una orden escrita por un Gestor CAE en un <b>plan propuesto</b>: qué
/// orden del catálogo pide, qué valor de la cartera nombra para cada dato y en qué
/// Tenant beneficiario se ejecutaría. No ejecuta nada: el plan se confirma con un
/// Enter (<see cref="OrdenAsistida.RequiereConfirmacion"/>) y lo ejecutan después
/// los Commands de <see cref="OrdenAsistida.Ejecucion"/>.
/// <para>
/// El Tenant de la pantalla es el <see cref="ITenantActual"/>: es el de serie,
/// pero mandan los datos de la orden (<see cref="ResolucionTenantDestino"/>).
/// <paramref name="TenantElegido"/> es el que el Gestor CAE haya fijado a mano en
/// el chip del chat; tiene que ser de su cartera.
/// </para>
/// <para>
/// Nivel 0 (DEC-33), el mismo control que <c>PreguntarAlAsistenteQuery</c>: antes
/// de que el texto salga hacia el proveedor, el Tenant de la pantalla y todos los
/// Tenants de la cartera tienen que tener instrucción de tratamiento con IA
/// vigente (<see cref="ComprobarInstruccionIaCarteraQuery"/>); si falta en alguno,
/// falla cerrado y dice cuál. Los candidatos solo salen de los Tenants que esa
/// comprobación dio por buenos: uno que aparezca después sin haberse comprobado
/// también falla cerrado.
/// </para>
/// </summary>
[AreaDelEncargo("AsistenteIa")]
public record ProponerPlanAsistenteQuery(string Texto, Guid? TenantElegido = null) : IRequest<Result<PlanPropuestoDto>>;

public enum SituacionPlan
{
    /// <summary>La orden es del catálogo: hay plan que revisar y confirmar.</summary>
    Propuesto,

    /// <summary>El modelo se abstuvo: el texto no pide ninguna orden del catálogo.</summary>
    NoEntendido,
}

/// <summary>
/// Un dato de la orden. Con <paramref name="CandidatoId"/> el asistente ha elegido
/// un valor de la cartera; sin él, o el modelo se abstuvo o el dato todavía no se
/// resuelve aquí (<paramref name="Pendiente"/> dice por qué).
/// <paramref name="Valor"/> es lo que el Gestor CAE completó a mano en el plan
/// (<see cref="CompletarPlanTareaAsistenteCommand"/>); un dato con valor ya no falta.
/// </summary>
public record DatoPropuestoDto(
    string Campo,
    string Descripcion,
    bool Obligatorio,
    Guid? CandidatoId,
    string? Nombre,
    Guid? TenantId,
    int Confianza,
    string? Pendiente,
    ValorDatoPlanDto? Valor = null)
{
    public bool Completo => CandidatoId is not null || Valor is { Completo: true };
}

/// <param name="DestinoEsLaPantalla">
/// El Tenant destino es el Tenant efectivo de la sesión (la Empresa gestionada abierta en
/// «Trabajando en»). Vega solo ejecuta ahí: con otro destino el plan no se confirma y la
/// persona tiene que cambiar primero la Empresa gestionada.
/// </param>
/// <param name="Avisos">
/// Avisos de los datos completados a mano y de los que no se pudieron preguntar; uno bloqueante impide confirmar.
/// </param>
public record PlanPropuestoDto(
    SituacionPlan Situacion,
    string? OrdenId,
    int ConfianzaOrden,
    IReadOnlyList<DatoPropuestoDto> Datos,
    TenantDestinoDto? Destino,
    bool Ejecutable,
    string? Limitacion,
    bool DestinoEsLaPantalla = true,
    IReadOnlyList<AvisoPasoTareaAsistente>? Avisos = null)
{
    /// <summary>
    /// Se puede confirmar con Enter: la orden es ejecutable, el Tenant no bloquea
    /// ni está por elegir y es el de la pantalla, no falta ningún dato obligatorio y
    /// no hay ningún aviso bloqueante.
    /// </summary>
    public bool Confirmable =>
        Situacion == SituacionPlan.Propuesto
        && Ejecutable
        && Destino is { Situacion: SituacionTenantDestino.Unico }
        && DestinoEsLaPantalla
        && Datos.Where(d => d.Obligatorio).All(d => d.Completo)
        && (Avisos ?? []).All(a => a.Gravedad != GravedadAvisoPasoTareaAsistente.Bloqueante);
}

public class ProponerPlanAsistenteQueryHandler(
    IMediator mediator,
    IDecisionesCerradasAsistenteService decisiones,
    IInstruccionTratamientoIaService instruccionTratamientoIa,
    ITenantActual tenantActual,
    LimitadorConsultaIa limitador)
    : IRequestHandler<ProponerPlanAsistenteQuery, Result<PlanPropuestoDto>>
{
    private const string PendienteSinConstructor = "Este dato todavía no lo resuelve el asistente: complétalo en el plan.";
    private const string PendienteSinPreguntar = "No hemos podido buscar este dato en tu cartera: elígelo en el plan.";
    private const string PendienteNoEsSeleccion = "Este dato se completa en el plan.";

    private static readonly CampoDeOrden CampoTenantImplicito = new(
        ObtenerCandidatosAsistenteQueryHandler.CampoTenant, FormaDeExtraccion.SeleccionDeCatalogo, Obligatorio: false,
        "Tenant en el que se trabaja, solo si la orden lo nombra.");

    public async Task<Result<PlanPropuestoDto>> Handle(ProponerPlanAsistenteQuery request, CancellationToken cancellationToken)
    {
        if (tenantActual.TenantId is not { } tenantPantalla || tenantPantalla == Guid.Empty)
            return Result.Fallo<PlanPropuestoDto>(Error.Crear(ErrorIaNoHabilitada.Codigo, ErrorIaNoHabilitada.SinInstruccion));
        if (!await instruccionTratamientoIa.EstaHabilitadaAsync(tenantPantalla, cancellationToken))
            return Result.Fallo<PlanPropuestoDto>(await ErrorIaNoHabilitada.CrearAsync(instruccionTratamientoIa, tenantPantalla, cancellationToken));

        var cartera = await mediator.Send(new ComprobarInstruccionIaCarteraQuery(), cancellationToken);
        if (cartera.ErrorSiFalta() is { } sinInstruccion)
            return Result.Fallo<PlanPropuestoDto>(sinInstruccion);

        // OWASP API4 / ASVS V11.1.4: antes de que el texto salga al proveedor, una sola
        // reserva por propuesta en la cuota del Tenant efectivo de la sesión (el de la
        // pantalla, también en la operación delegada), aunque luego haya dos llamadas.
        if (limitador.IntentarReservarPropuesta(tenantPantalla) is { } errorCuota)
            return Result.Fallo<PlanPropuestoDto>(errorCuota);

        var clasificacion = await decisiones.ClasificarOrdenAsync(request.Texto, cancellationToken);
        if (clasificacion.EsFallido)
            return Result.Fallo<PlanPropuestoDto>(clasificacion.Error);

        if (clasificacion.Valor.OrdenId is not { } ordenId || CatalogoOrdenesAsistente.PorId(ordenId) is not { } orden)
            return new PlanPropuestoDto(SituacionPlan.NoEntendido, null, clasificacion.Valor.Confianza, [], null, false, null);

        var campos = orden.Campos.ToList();
        var seleccionables = campos
            .Where(c => c.Forma == FormaDeExtraccion.SeleccionDeCatalogo
                && ObtenerCandidatosAsistenteQueryHandler.CamposConCandidatos.Contains(c.Nombre))
            .ToList();
        // Lo que el Gestor CAE escribe manda: si nombra un Tenant, cuenta aunque
        // la orden del catálogo no declare el campo.
        if (seleccionables.All(c => c.Nombre != CampoTenantImplicito.Nombre))
            seleccionables.Add(CampoTenantImplicito);

        var candidatos = await mediator.Send(
            new ObtenerCandidatosAsistenteQuery(seleccionables.Select(c => c.Nombre).ToList()), cancellationToken);

        // La cartera leída ahora tiene que ser la que se comprobó: un Tenant que
        // haya entrado entre las dos lecturas no tiene la instrucción verificada,
        // y sus candidatos no viajan. El texto ya salió para clasificar la orden
        // (con la cartera comprobada), así que el mensaje no puede decir que no.
        var conInstruccion = cartera.ConInstruccion.Select(t => t.TenantId).ToHashSet();
        var sinComprobar = candidatos.Tenants.Where(t => !conInstruccion.Contains(t.TenantId)).ToList();
        if (sinComprobar.Count > 0)
            return Result.Fallo<PlanPropuestoDto>(Error.Crear(
                InstruccionIaCarteraDto.CodigoError,
                $"Tu cartera ha cambiado mientras se preparaba el plan: {string.Join(", ", sinComprobar.Select(t => t.Nombre))} no se ha comprobado. El plan no sigue; vuelve a escribir la orden."));

        if (request.TenantElegido is { } elegido && candidatos.Tenants.All(t => t.TenantId != elegido))
            return Result.Fallo<PlanPropuestoDto>(Error.Crear(
                "AsistenteIa.TenantFueraDeCartera",
                "La organización elegida no es de tu cartera."));

        IReadOnlyList<SeleccionCandidatoDto> elegidos = [];
        var sinPreguntar = new List<CampoDeOrden>();
        if (candidatos.Tenants.Count > 0)
        {
            var solicitadas = PlanDecisionCerrada.SeleccionesValidas(request.Texto, seleccionables
                .Select(c => new SeleccionSolicitadaDto(c, candidatos.PorCampo[c.Nombre].Select(x => x.ParaDecision()).ToList())));
            sinPreguntar.AddRange(campos.Where(c => c.Nombre != CampoTenantImplicito.Nombre && seleccionables.Contains(c)
                && candidatos.PorCampo[c.Nombre].Count > 0 && solicitadas.All(s => s.Campo.Nombre != c.Nombre)));
            // Un dato que no se puede preguntar queda pendiente en el plan. El Tenant no: si la orden nombra otro y no se
            // pregunta, el plan iría al de la pantalla sin avisar. Con uno elegido a mano ya no hay duda.
            if (candidatos.Tenants.Count > 1 && request.TenantElegido is null
                && solicitadas.All(s => s.Campo.Nombre != CampoTenantImplicito.Nombre))
                return Result.Fallo<PlanPropuestoDto>(Error.Crear(
                    "AsistenteIa.TenantSinDistinguir",
                    "Tu cartera tiene demasiadas organizaciones, o dos que se llaman igual, y no podemos saber a cuál se refiere la orden. Ábrela en «Trabajando en» y haz la gestión desde sus pantallas."));
            if (solicitadas.Count > 0)
            {
                var seleccion = await decisiones.SeleccionarCandidatosAsync(request.Texto, solicitadas, cancellationToken);
                if (seleccion.EsFallido)
                    return Result.Fallo<PlanPropuestoDto>(seleccion.Error);
                // Un Id que no estaba entre los candidatos enviados no es de la
                // cartera: incumple el contrato del servicio y se trata como
                // abstención, nunca como dato del plan ni como pista del Tenant.
                var enviados = solicitadas.ToDictionary(s => s.Campo.Nombre, s => s.Candidatos, StringComparer.Ordinal);
                elegidos = seleccion.Valor
                    .Where(s => enviados.ContainsKey(s.Campo))
                    .Select(s => s.CandidatoId is { } id
                        && enviados[s.Campo].All(c => c.Id != id)
                            ? s with { CandidatoId = null, Confianza = 0 }
                            : s)
                    .ToList();
            }
        }

        var destino = ResolucionTenantDestino.Resolver(candidatos, elegidos, request.TenantElegido, tenantPantalla);

        var porCampo = elegidos.ToDictionary(s => s.Campo, StringComparer.Ordinal);
        var datos = campos.Select(c => sinPreguntar.Contains(c)
            ? new DatoPropuestoDto(c.Nombre, c.Descripcion, c.Obligatorio, null, null, null, 0, PendienteSinPreguntar)
            : Dato(c, porCampo, candidatos)).ToList();
        // Ejecutable de verdad: la orden lo es en el catálogo Y Vega sabe ejecutarla
        // (EjecucionPlanAsistente). Las que no, se dicen en lenguaje de producto.
        var ejecutable = orden.Ejecutable && EjecucionPlanAsistente.SabeEjecutar(orden.Id);
        var limitacion = !ejecutable
            ? EjecucionPlanAsistente.TextoNoLaHaceVega
            : string.IsNullOrWhiteSpace(orden.Limitacion) ? null : orden.Limitacion;
        return new PlanPropuestoDto(
            SituacionPlan.Propuesto, orden.Id, clasificacion.Valor.Confianza, datos, destino,
            ejecutable, limitacion,
            DestinoEsLaPantalla: destino.Tenant is null || destino.Tenant.TenantId == tenantPantalla,
            Avisos: sinPreguntar.Count == 0 ? null : [AvisoSinPreguntar(sinPreguntar, candidatos.Tenants.Count > 1)]);
    }

    /// <summary>
    /// Lo que no se preguntó tampoco sitúa el Tenant ni descubre una mezcla: el destino puede ser el de la pantalla sin que la
    /// orden lo diga, y la persona tiene que saberlo antes de elegir a mano.
    /// </summary>
    private static AvisoPasoTareaAsistente AvisoSinPreguntar(IReadOnlyList<CampoDeOrden> campos, bool variosTenants) => new(
        GravedadAvisoPasoTareaAsistente.Advertencia,
        $"No hemos podido buscar en tu cartera: {string.Join("; ", campos.Select(c => c.Nombre.Replace('_', ' ')))}. "
        + (variosTenants
            ? "Comprueba que la organización del plan es la correcta y elige esos datos a mano."
            : "Elige esos datos a mano."),
        campos[0].Nombre);

    /// <summary>El aviso de los datos sin preguntar sigue siendo cierto al editar el plan, que rehace los demás avisos.</summary>
    internal static bool EsAvisoSinPreguntar(AvisoPasoTareaAsistente aviso) =>
        aviso.Gravedad == GravedadAvisoPasoTareaAsistente.Advertencia
        && aviso.Campo is { } campo && ObtenerCandidatosAsistenteQueryHandler.CamposConCandidatos.Contains(campo);

    private static DatoPropuestoDto Dato(
        CampoDeOrden campo, IReadOnlyDictionary<string, SeleccionCandidatoDto> porCampo, CandidatosAsistenteDto candidatos)
    {
        if (campo.Forma != FormaDeExtraccion.SeleccionDeCatalogo)
            return new(campo.Nombre, campo.Descripcion, campo.Obligatorio, null, null, null, 0, PendienteNoEsSeleccion);
        if (!ObtenerCandidatosAsistenteQueryHandler.CamposConCandidatos.Contains(campo.Nombre))
            return new(campo.Nombre, campo.Descripcion, campo.Obligatorio, null, null, null, 0, PendienteSinConstructor);
        if (!porCampo.TryGetValue(campo.Nombre, out var eleccion) || eleccion.CandidatoId is not { } id)
            return new(campo.Nombre, campo.Descripcion, campo.Obligatorio, null, null, null, eleccion?.Confianza ?? 0, null);

        var candidato = candidatos.PorCampo[campo.Nombre].First(c => c.Id == id);
        return new(campo.Nombre, campo.Descripcion, campo.Obligatorio, id, candidato.Nombre, candidato.TenantId, eleccion.Confianza, null);
    }
}
