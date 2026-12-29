using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.PendientesValidacion;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Inbound.ContratosAcceso.Informes;

/// <summary>
/// Cuántos días antes de caducar se avisa de un requisito que sigue al día (Chris, 2026-11-25, Q19 y Q20). El valor es el número de
/// días que faltan hasta el vencimiento.
/// </summary>
public enum OlaAvisoVencimientoInbound
{
    Dias30 = 30,
    Dias15 = 15,
    Dias7 = 7,
}

/// <summary>
/// La única lista de los plazos de aviso: los valores de <see cref="OlaAvisoVencimientoInbound"/>. Los comparten el selector de
/// reclamación (IN-52a) y el servicio diario de caducidades (IN-42), de modo que un plazo nuevo se añade en un solo sitio.
/// </summary>
internal static class OlasAvisoVencimientoInbound
{
    public static readonly IReadOnlyList<int> Dias = Enum.GetValues<OlaAvisoVencimientoInbound>().Select(o => (int)o).ToArray();

    /// <summary>
    /// La ola más pequeña que cubre vencer dentro de <paramref name="diasHastaElVencimiento"/> días (<c>ola &gt;= días</c>: a 29 la
    /// de 30, a 6 la de 7), o <c>null</c> si faltan más que la mayor o ya no falta ninguno (<c>días &lt; 1</c>).
    /// </summary>
    public static OlaAvisoVencimientoInbound? LaMasPequenaQueCubre(int diasHastaElVencimiento)
    {
        if (diasHastaElVencimiento < 1)
            return null;
        var cubren = Dias.Where(d => d >= diasHastaElVencimiento).ToList();
        return cubren.Count == 0 ? null : (OlaAvisoVencimientoInbound)cubren.Min();
    }
}

/// <summary>
/// Qué avisos de vencimiento devuelve el selector. Los dos modos comparten el universo, la autorización y los Pendientes; solo
/// cambia qué requisito al día entra en Avisos (Chris, 2026-12-02, «Rango hasta 30 días»).
/// </summary>
public enum ModoAvisosVencimientoInbound
{
    /// <summary>Reclamo automático diario: solo lo que vence exactamente dentro de 30, 15 o 7 días, con su ola.</summary>
    OlasDelDia = 0,

    /// <summary>Pantalla «Documentación pendiente»: todo lo que vence desde el día pedido hasta 30 días después, ambos incluidos.</summary>
    Proximos30Dias = 1,
}

/// <summary>
/// Un requisito obligatorio que no está al día, o que lo está solo por su tolerancia, de la Empresa contratista o de uno de sus
/// Trabajadores en un contrato de acceso. <see cref="Causa"/> y <see cref="Vencimiento"/> van vacíos cuando el tipo revela salud:
/// no se dice por qué un certificado de aptitud no acredita ni si está vencido (como «Aptos hoy», art. 9 RGPD).
/// </summary>
public record RequisitoPendienteDto(
    Guid ContratoAccesoId, Guid CentroId, Guid TipoDocumentoId, string Requisito, SujetoDelRequisitoInbound Sujeto,
    Guid? TrabajadorOrigenId, string? Trabajador, bool EnTolerancia, CausaNoAptitudInbound? Causa, DateOnly? Vencimiento);

/// <summary>
/// Un requisito al día que vence pronto: exactamente dentro de 30, 15 o 7 días (<see cref="ModoAvisosVencimientoInbound.OlasDelDia"/>,
/// con <see cref="Ola"/>) o en los próximos 30 días (<see cref="ModoAvisosVencimientoInbound.Proximos30Dias"/>, sin ola). Si el tipo
/// revela salud, ni <see cref="Vencimiento"/> ni <see cref="Ola"/> (que, con el día, da la fecha) salen del selector (Chris,
/// 2026-12-02, «Ocultarla en ambos»).
/// </summary>
public record AvisoVencimientoDto(
    Guid ContratoAccesoId, Guid CentroId, Guid TipoDocumentoId, string Requisito, SujetoDelRequisitoInbound Sujeto,
    Guid? TrabajadorOrigenId, string? Trabajador, OlaAvisoVencimientoInbound? Ola, DateOnly? Vencimiento);

/// <summary>
/// Lo que hay que reclamar a una Empresa contratista. Sin contacto: el modelo no tiene un contacto de reclamación de la Empresa
/// contratista legible desde el Tenant TCE (ver <see cref="ObtenerReclamacionRequisitosInboundQueryHandler"/>); quien envía
/// resuelve el destinatario con <see cref="EmpresaContratistaId"/>.
/// </summary>
public record ReclamacionEmpresaContratistaDto(
    Guid EmpresaContratistaId, string? EmpresaContratista, IReadOnlyList<RequisitoPendienteDto> Pendientes,
    IReadOnlyList<AvisoVencimientoDto> Avisos);

/// <summary>
/// Asignaciones confirmadas con requisitos sin evidencia propia. La ausencia de una entrada B-21 no demuestra que falte la subida.
/// Solo recuentos: ni qué Trabajador es ni qué requisito. <paramref name="EmpresaContratista"/> va vacío si el actor no puede leer
/// esa razón social, como en <see cref="ReclamacionEmpresaContratistaDto"/>.
/// </summary>
public sealed record ComprobacionDocumentalInboundDto(Guid CentroId, Guid ContratoAccesoId, Guid EmpresaContratistaId,
    int TrabajadoresSinEvidencia, int RequisitosPorComprobar, int RequisitosEnValidacion, string? EmpresaContratista = null);

/// <summary>Lo que el Gestor CAE tiene que reclamar en el día de negocio de la petición, agrupado por Empresa contratista.</summary>
/// <param name="EmpresasContratistas">Empresas contratistas con pendientes o avisos.</param>
/// <param name="ParticipacionesSinValorar">Participaciones vigentes de la cartera visible sin vínculo único con un Tenant TEC.</param>
public record ReclamacionRequisitosInboundDto(
    IReadOnlyList<ReclamacionEmpresaContratistaDto> EmpresasContratistas, int ParticipacionesSinValorar = 0)
{
    public static ReclamacionRequisitosInboundDto Vacio { get; } = new([]);
    public IReadOnlyList<ComprobacionDocumentalInboundDto> Comprobaciones { get; init; } = [];

    /// <summary>
    /// Las <see cref="Comprobaciones"/> a las que les queda algún requisito por reclamar: si todo está subido y espera veredicto, no
    /// (IN-D7). Es la regla única del contador del Inicio y de la pantalla «Documentación pendiente».
    /// </summary>
    public IEnumerable<ComprobacionDocumentalInboundDto> ComprobacionesPorReclamar =>
        Comprobaciones.Where(c => c.RequisitosPorComprobar > 0);
}

/// <summary>
/// Selector de la reclamación de requisitos Inbound (IN-52a): para el Tenant TCE del contexto y un día de negocio
/// (<paramref name="Dia"/>; sin él, hoy), qué hay que reclamar a cada Empresa contratista. No envía nada ni recuerda qué se
/// reclamó: el envío y la programación diaria son de Comunicaciones. <paramref name="Dia"/> sirve para ver o programar un día de
/// hoy en adelante: el valorador lee las evidencias tal como están ahora, así que un día pasado no reconstruye lo que entonces se
/// habría reclamado; lo rechaza <see cref="ObtenerReclamacionRequisitosInboundQueryValidator"/> y, sin el pipeline, el handler lo
/// trata como hoy. <paramref name="Modo"/> elige los avisos: las olas exactas del reclamo diario o el rango de 30 días de la
/// pantalla.
/// Sin línea Inbound vigente devuelve <c>null</c> porque no se pueden consultar las asignaciones confirmadas.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ObtenerReclamacionRequisitosInboundQuery(
    DateOnly? Dia = null, ModoAvisosVencimientoInbound Modo = ModoAvisosVencimientoInbound.OlasDelDia)
    : IRequest<ReclamacionRequisitosInboundDto?>;

/// <summary>Rechaza un día anterior a hoy y un modo fuera de la lista antes de leer nada.</summary>
public class ObtenerReclamacionRequisitosInboundQueryValidator : AbstractValidator<ObtenerReclamacionRequisitosInboundQuery>
{
    public ObtenerReclamacionRequisitosInboundQueryValidator()
    {
        RuleFor(q => q.Dia)
            .Must(dia => dia is not { } d || d >= DiaDeNegocio.Hoy())
            .WithMessage("El día de la reclamación no puede ser anterior a hoy.");
        RuleFor(q => q.Modo).IsInEnum();
    }
}

/// <summary>
/// <b>Qué entra.</b> Solo Centros que no están dados de baja. Con el mismo valorador que «Aptos hoy», la portería y el informe de cumplimiento
/// (<see cref="ValoradorRequisitoInbound"/>), solo requisitos obligatorios (activos, que bloquean el acceso; vehículo y máquina
/// fuera). (1) Pendientes: los que no están al día (sin documento validado, con el último rechazado, vencidos) y los que están al
/// día solo por su tolerancia (vencidos, marcados <c>EnTolerancia</c>). (2) Avisos: los al día que vencen pronto. Con
/// <see cref="ModoAvisosVencimientoInbound.OlasDelDia"/>, exactamente dentro de 30, 15 o 7 días (a 29 o 16 no se avisa; un
/// requisito sale como mucho en una ola por día). Con <see cref="ModoAvisosVencimientoInbound.Proximos30Dias"/>, todo lo que
/// vence entre el día pedido y 30 días después, ambos incluidos. Un opcional no sale nunca.
///
/// <para>
/// <b>IN-D7: lo subido sin validar no se reclama.</b> Un documento que la Empresa contratista ya subió y que el Gestor CAE aún no
/// ha validado no se reclama; uno rechazado, sí (Chris, 2026-11-30). La fuente es el índice de documentos por validar del Tenant
/// TCE (B-21, <see cref="IPendientesValidacionInboundQueryContext"/>). El requisito no sale ni en Pendientes ni en Avisos solo si
/// cada uno de sus niveles (una capa que lo exige: el Centro, las exigencias del Cliente empresarial, una Actividad...) tiene al
/// menos una entrada pendiente de veredicto del mismo contrato de acceso, el mismo sujeto (la Empresa contratista o el mismo
/// Trabajador) y un tipo que acredite ese nivel, el propio o el de una equivalencia activa sin tipos archivados.
/// Los tipos no se juntan entre niveles, porque el valorador valora cada nivel
/// con los suyos y se queda con el peor: lo subido de un tipo equivalente solo para el Centro no oculta un requisito que las
/// exigencias del Cliente empresarial piden del tipo propio sin equivalencia. Lo subido para otro contrato de acceso, aunque sea
/// de la misma Empresa contratista y del mismo Centro, no cuenta. También un Aviso es una reclamación, y lo que lo renovaría ya
/// está subido. Un veredicto o una retirada sacan la entrada de pendientes, así que un rechazo vuelve a reclamarse. Huecos: (a) una entrada sin tipo del catálogo del Tenant TCE (sin correspondencia de
/// tipos) no se puede cruzar y el requisito se sigue reclamando; (b) el índice lo llena el procesador de B-12b: hasta que exista,
/// está vacío y el filtro no quita nada.
/// </para>
///
/// <para>
/// <b>Actividades del contrato con fecha (B15b-5).</b> Las asignaciones se leen con su vigencia actual, como en la aptitud.
/// Las Actividades y los ajustes se valoran en el día pedido. No se reclama
/// lo de una Actividad que aún no vale ese día (anulada, cerrada antes, con primer día posterior o de un contrato que aún no ha
/// empezado), igual que lo de un ajuste que aún no ha empezado. Con un <c>Dia</c> futuro cuentan las Actividades vigentes ese
/// día. Las caducidades (<c>EmisorCaducidadesInbound</c>) comparten la valoración de las Actividades y los ajustes.
/// </para>
///
/// <para>
/// <b>Autorización.</b> Como el informe: <see cref="CapacidadInbound.ValidarInbound"/>, actor del lado de gestión y recorte por
/// Asignación de Cartera (Centros y Clientes empresariales que ve), y el Tenant del contexto con su RLS. Sin ellas, vacío.
/// </para>
///
/// <para>
/// <b>Huecos declarados.</b> (1) Contacto: no hay en el modelo un contacto de reclamación de la Empresa contratista que el Tenant
/// TCE pueda leer (el contacto de reclamación es de la Delegación de Empresa, del Tenant de la contratista, y el Usuario del portal
/// pertenece a ese otro Tenant): solo se devuelve su <c>EmpresaContratistaId</c> para resolver el contacto.
/// (2) Un «No aplica» vigente en todos los niveles deja el requisito cumplido y sin aviso.
/// (3) La unidad es el requisito por sujeto y Participación vigente, como en el informe. Sin vínculo único con el Tenant TEC solo se cuenta la
/// Participación como sin valorar, sin atribuir la fila a ninguna Empresa contratista. (4) Solo se reclama al Trabajador con evidencia y
/// asignación confirmada y vigente. La consulta interactiva de hoy cuenta aparte las asignaciones sin evidencias con requisitos exigibles.
/// Con un <c>Dia</c> futuro se omiten los Trabajadores de un contrato que hoy aún no ha empezado, aunque ya esté vigente
/// el día pedido, porque las asignaciones se consultan con la vigencia de hoy.
/// (5) Si el tipo revela salud, ni un Pendiente ni un Aviso llevan la fecha de vencimiento, y el Pendiente tampoco la causa ni el Aviso la ola (Chris,
/// 2026-12-02, «Ocultarla en ambos»). Que el Aviso exista sí dice que vence en los próximos 30 días (o, con las olas, a 30, 15 o 7),
/// y varias peticiones con días futuros distintos acotan la fecha: el día en que deja de salir como Aviso y pasa a Pendiente (sin
/// tolerancia, R-6) es el vencimiento. No da más que lo que ya ve quien tiene <see cref="CapacidadInbound.ValidarInbound"/> (la
/// fecha del original en la cola de validación) ni que la serie diaria de olas; acotar <c>Dia</c> por arriba queda por decidir.
/// (6) Como en el informe, <c>SePideA</c> usa <c>ContratoAcceso.PaisEmpresaContratista</c> para todas las Participaciones.
/// Hay que resolver el país de cada Empresa contratista antes de permitir un segundo vínculo con un Tenant TEC.
/// </para>
/// </summary>
public class ObtenerReclamacionRequisitosInboundQueryHandler(
    IContratosAccesoQueryContext contratosContext,
    IEvidenciasInboundQueryContext evidenciasContext,
    IPendientesValidacionInboundQueryContext pendientesValidacionContext,
    IVeredictosInboundQueryContext veredictosContext,
    IPlantillasRequisitosQueryContext plantillasContext,
    ITiposDocumentoQueryContext tiposContext,
    IEmpresasQueryContext empresasContext,
    IAlcanceDatosService alcanceDatos,
    IAutorizacionInbound autorizacionInbound,
    ICurrentUserService usuario,
    ISender mediador,
    IInvalidadorAlcance invalidador,
    ILogger<ObtenerReclamacionRequisitosInboundQueryHandler>? registro = null,
    TimeProvider? reloj = null)
    : IRequestHandler<ObtenerReclamacionRequisitosInboundQuery, ReclamacionRequisitosInboundDto?>
{
    private static readonly IReadOnlyList<int> OlasEnDias = OlasAvisoVencimientoInbound.Dias;

    /// <summary>Hasta cuántos días después del día pedido entra un vencimiento en <see cref="ModoAvisosVencimientoInbound.Proximos30Dias"/>.</summary>
    public const int DiasDelRangoDeAvisos = 30;

    public async Task<ReclamacionRequisitosInboundDto?> Handle(
        ObtenerReclamacionRequisitosInboundQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken))
            return ReclamacionRequisitosInboundDto.Vacio;
        if (!await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return ReclamacionRequisitosInboundDto.Vacio;
        if (!await mediador.Send(new LineaInboundVigenteQuery(), cancellationToken))
            return null;

        // Un día pasado lo rechaza el validador; sin el pipeline, se trata como hoy (ver la petición).
        var corte = (reloj ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        var diaDeNegocio = DiaDeNegocio.De(corte);
        var hoy = request.Dia is { } pedido && pedido > diaDeNegocio ? pedido : diaDeNegocio;
        var enRango = request.Modo == ModoAvisosVencimientoInbound.Proximos30Dias;
        var incluirComprobaciones = enRango && hoy == diaDeNegocio;
        var usuarioInicial = await usuario.ObtenerUsuarioActualIdAsync();
        var carteraInicial = (await ContratoAccesoAutorizacion.CarteraDeClientesEmpresarialesAsync(
            alcanceDatos, cancellationToken))?.ToHashSet();
        var comprobaciones = new List<ComprobacionDocumentalInboundDto>();
        var pendientes = new List<(Guid EmpresaId, RequisitoPendienteDto Fila)>();
        var avisos = new List<(Guid EmpresaId, AvisoVencimientoDto Fila)>();
        var centroIds = await ValoracionCumplimientoInbound.CentrosDelInformeAsync(
            contratosContext, alcanceDatos, hoy, cancellationToken, incluirSinVinculo: true);
        var sinValorar = 0;
        var centros = await ValoracionCumplimientoInbound.CargarCentrosAsync(
            contratosContext, evidenciasContext, plantillasContext, tiposContext, alcanceDatos, centroIds, hoy,
            cancellationToken, registroVinculos: registro, informarSinValorar: total => sinValorar = total,
            incluirAsignadosSinEvidencia: incluirComprobaciones);
        // B-21 identifica al Tenant TEC por el vínculo del contrato. No atribuir una subida al resto
        // de Participaciones ni extrapolarla a un reingreso futuro.
        var participantes = new Dictionary<Guid, (Guid Id, bool ExigeFecha)>();
        foreach (var contrato in centros.SelectMany(c => c.Contratos))
            if (contrato.TenantContratistaId is { } origen
                && contrato.ParticipacionVigenteDe(origen, diaDeNegocio) is { } actual)
                participantes.Add(contrato.Id, (actual.Id, contrato.Participaciones.Count > 1));
        var subidosSinValidar = await SubidosSinValidarAsync(participantes, corte, cancellationToken);
        foreach (var centro in centros)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var (contratoId, participacion, requisitos) in ValoracionCumplimientoInbound.ValorarPorParticipacion(centro, hoy))
            {
                var empresaId = participacion.EmpresaContratistaId;
                var conEvidencia = incluirComprobaciones ? centro.Evidencias[contratoId]
                    .Where(e => e.TenantOrigenId == participacion.TenantContratistaId && e.TrabajadorOrigenId.HasValue
                        && participacion.AdmiteSubida(e.SubidoEnUtc))
                    .Select(e => e.TrabajadorOrigenId!.Value).ToHashSet() : null;
                var sinEvidencia = new HashSet<Guid>();
                int porComprobar = 0, enValidacion = 0;
                foreach (var r in requisitos)
                {
                    // IN-D7: si ya está subido y espera veredicto, no se reclama (ni como Pendiente ni como Aviso).
                    // Cada nivel tiene que tener algo suyo subido para este contrato y este sujeto.
                    var subido = r.LoCubreLoSubidoSinValidar(tipo =>
                            subidosSinValidar.TryGetValue((participacion.Id, r.TrabajadorOrigenId, tipo), out var entrada)
                            && participacion.AdmiteSubida(entrada));
                    if (conEvidencia is not null && r.TrabajadorOrigenId is { } trabajador && !conEvidencia.Contains(trabajador))
                    {
                        if (!r.Valorado.NoAplica)
                        {
                            sinEvidencia.Add(trabajador);
                            if (subido)
                                enValidacion++;
                            else
                                porComprobar++;
                        }
                        continue;
                    }
                    if (subido)
                        continue;

                    var resultado = r.Valorado.Resultado;
                    if (resultado.Estado == EstadoAptitudInbound.Apto)
                    {
                        // Con las olas, una por requisito y día: el vencimiento cae exactamente a 30, 15 o 7 días. Con el rango,
                        // cualquier día entre hoy y 30 días después.
                        if (resultado.Vencimiento is { } vence && vence.DayNumber - hoy.DayNumber is var dias
                            && (enRango ? dias is >= 0 and <= DiasDelRangoDeAvisos : OlasEnDias.Contains(dias)))
                        {
                            var revelaSalud = r.Valorado.RevelaSalud;
                            avisos.Add((empresaId, new AvisoVencimientoDto(
                                contratoId, centro.CentroId, r.TipoDocumentoId, r.Valorado.Nombre, r.Valorado.Sujeto,
                                r.TrabajadorOrigenId, r.TrabajadorNombre,
                                enRango || revelaSalud ? null : (OlaAvisoVencimientoInbound)dias,
                                revelaSalud ? null : vence)));
                        }
                    }
                    else
                    {
                        pendientes.Add((empresaId, new RequisitoPendienteDto(
                            contratoId, centro.CentroId, r.TipoDocumentoId, r.Valorado.Nombre, r.Valorado.Sujeto,
                            r.TrabajadorOrigenId, r.TrabajadorNombre, resultado.Estado == EstadoAptitudInbound.EnTolerancia,
                            r.Valorado.RevelaSalud ? null : r.Valorado.CausaParaMostrar, r.Valorado.RevelaSalud ? null : resultado.Vencimiento)));
                    }
                }
                if (sinEvidencia.Count > 0)
                    comprobaciones.Add(new(centro.CentroId, contratoId, empresaId, sinEvidencia.Count, porComprobar, enValidacion));
            }
        }

        invalidador.Invalidar();
        if (DiaDeNegocio.De((reloj ?? TimeProvider.System).GetUtcNow().UtcDateTime) != diaDeNegocio
            || await usuario.ObtenerUsuarioActualIdAsync() != usuarioInicial
            || !await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken)
            || !await alcanceDatos.OperaDesdeElLadoDeGestionAsync(cancellationToken))
            return ReclamacionRequisitosInboundDto.Vacio;
        if (!await mediador.Send(new LineaInboundVigenteQuery(), cancellationToken))
            return null;
        var permitidos = await alcanceDatos.ObtenerCentroIdsVisiblesAsync(cancellationToken);
        if (permitidos is not null && centroIds.Any(id => !permitidos.Contains(id))
            || !ObtenerInicioInboundQueryHandler.MismaCartera(carteraInicial,
                await ContratoAccesoAutorizacion.CarteraDeClientesEmpresarialesAsync(alcanceDatos, cancellationToken)))
            return ReclamacionRequisitosInboundDto.Vacio;
        var ids = centros.SelectMany(c => c.Contratos).Select(c => c.Id).Distinct().ToArray();
        var actuales = await ContratoAccesoAutorizacion.VisiblesAsync(
            contratosContext.ContratosAcceso.Where(c => ids.Contains(c.Id)), alcanceDatos, cancellationToken);
        if (await actuales.CountAsync(cancellationToken) != ids.Length)
            return ReclamacionRequisitosInboundDto.Vacio;
        // Un contrato que ha dejado de contar durante la lectura (suspendido, fuera de vigencia o con su Centro dado de baja) no se
        // reclama; lo de los demás se conserva. Las Participaciones sin valorar son un total de la lectura y no se descuentan.
        var vigentes = contratosContext.CentrosVigentes;
        var queCuentan = (await actuales.Where(c => c.Estado == EstadoContratoAcceso.Activo && vigentes.Contains(c.CentroId))
            .Where(ContratoAcceso.EstaVigenteEn(hoy))
            .Select(c => c.Id).ToListAsync(cancellationToken)).ToHashSet();
        pendientes.RemoveAll(p => !queCuentan.Contains(p.Fila.ContratoAccesoId));
        avisos.RemoveAll(a => !queCuentan.Contains(a.Fila.ContratoAccesoId));
        comprobaciones.RemoveAll(c => !queCuentan.Contains(c.ContratoAccesoId));
        // Los nombres se leen al final: una razón social que ya no se puede presentar deja su fila sin nombre, no vacía la lista.
        var empresaIds = pendientes.Select(p => p.EmpresaId).Concat(avisos.Select(a => a.EmpresaId)).Distinct().ToList();
        var porNombrar = empresaIds.Concat(comprobaciones.Select(c => c.EmpresaContratistaId)).Distinct().ToList();
        var presentables = await EmpresasContratistasInbound.ParaPresentacionAsync(
            empresasContext.Empresas, alcanceDatos, usuario, cancellationToken);
        var nombres = await presentables
            .Where(e => porNombrar.Contains(e.Id))
            .Select(e => new { e.Id, e.RazonSocial })
            .ToDictionaryAsync(e => e.Id, e => e.RazonSocial, cancellationToken);
        var empresas = empresaIds
            .Select(id => new ReclamacionEmpresaContratistaDto(
                id, nombres.GetValueOrDefault(id),
                pendientes.Where(p => p.EmpresaId == id).Select(p => p.Fila)
                    .OrderBy(f => f.Requisito, StringComparer.CurrentCultureIgnoreCase).ThenBy(f => f.Trabajador).ThenBy(f => f.ContratoAccesoId).ToList(),
                avisos.Where(a => a.EmpresaId == id).Select(a => a.Fila)
                    .OrderBy(f => f.Vencimiento).ThenBy(f => f.Requisito, StringComparer.CurrentCultureIgnoreCase).ThenBy(f => f.Trabajador)
                    .ThenBy(f => f.ContratoAccesoId).ToList()))
            .OrderBy(e => e.EmpresaContratista, StringComparer.CurrentCultureIgnoreCase).ThenBy(e => e.EmpresaContratistaId)
            .ToList();
        return new ReclamacionRequisitosInboundDto(empresas, sinValorar)
        {
            Comprobaciones = comprobaciones.OrderBy(c => c.CentroId).ThenBy(c => c.ContratoAccesoId)
                .ThenBy(c => c.EmpresaContratistaId)
                .Select(c => c with { EmpresaContratista = nombres.GetValueOrDefault(c.EmpresaContratistaId) }).ToArray()
        };
    }

    /// <summary>
    /// Contrato, sujeto y tipo de lo que la Empresa contratista subió y espera veredicto en esos contratos (índice B-21). Solo las
    /// entradas pendientes y con tipo del catálogo de este Tenant TCE; los contratos son los visibles que ya recorrió el valorador.
    /// </summary>
    private async Task<Dictionary<(Guid ParticipacionId, Guid? TrabajadorOrigenId, Guid TipoDocumentoId), DateTime?>> SubidosSinValidarAsync(
        Dictionary<Guid, (Guid Id, bool ExigeFecha)> participantes, DateTime corte, CancellationToken cancellationToken)
    {
        var contratoIds = participantes.Keys.ToList();
        if (contratoIds.Count == 0)
            return [];

        var filas = await PendientesSinVeredicto.AlCorte(pendientesValidacionContext.PendientesValidacionInbound.AsNoTracking(),
                contratosContext.ContratosAcceso, evidenciasContext.EvidenciasInbound, veredictosContext.VeredictosInbound, corte)
            .Where(p => p.TipoDocumentoId != null && contratoIds.Contains(p.ContratoAccesoId))
            .Select(p => new { p.ContratoAccesoId, p.TrabajadorOrigenId, TipoDocumentoId = p.TipoDocumentoId!.Value, p.SubidoEnUtc })
            .ToListAsync(cancellationToken);
        return filas.Where(f => f.SubidoEnUtc.HasValue || !participantes[f.ContratoAccesoId].ExigeFecha)
            .GroupBy(f => (participantes[f.ContratoAccesoId].Id, f.TrabajadorOrigenId, f.TipoDocumentoId))
            .ToDictionary(g => g.Key, g => g.Max(f => f.SubidoEnUtc));
    }
}
