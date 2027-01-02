using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Trabajadores;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerQuienLee;

/// <summary>Cómo está la confirmación del par Tenant TEC–Tenant TCE (C3). La decide el Tenant TEC; su escritura es la PR 2 de B-09b.</summary>
public enum EstadoConfirmacionPar
{
    SinDecidir,
    Confirmado,
    Rechazado,
}

/// <summary>
/// Si un Tenant TCE lee hoy los Documentos del Tenant TEC y, si no, el primer motivo, en este orden de precedencia: primero
/// las decisiones del Tenant TEC sobre ese par (revocación y confirmación), que puede cambiar desde la pantalla; después
/// el contrato con Participación vigente; y al final el consentimiento único, que es el mismo para todos y la pantalla ya
/// enseña en su cabecera. La base evalúa la vigencia del contrato y de la Participación
/// (<see cref="ILectorContratosVinculadosTec.ContratosConParticipacionVigenteAsync"/>).
/// </summary>
public enum EstadoLecturaTenantTce
{
    /// <summary>Lee: consentimiento sin revocar, sin revocación del par, par Confirmado y algún contrato vinculado en vigor.</summary>
    Lee,

    /// <summary>El Tenant TEC le revocó la lectura y no la ha restablecido. Gana a cualquier otro motivo.</summary>
    RevocadaPorTi,

    /// <summary>El Tenant TEC no ha decidido todavía sobre el par (sin confirmación vigente).</summary>
    SinConfirmar,

    /// <summary>El Tenant TEC rechazó el par (confirmación vigente en estado Rechazado).</summary>
    Rechazado,

    /// <summary>Ningún contrato vinculado está en vigor hoy con una Participación vigente vinculada al Tenant TEC.</summary>
    SinContratoEnVigor,

    /// <summary>Todo lo del par se cumple, pero el Tenant TEC no tiene un consentimiento único sin revocar.</summary>
    SinConsentimiento,
}

/// <summary>
/// El consentimiento único vigente. Este panorama solo lo lee el propio Tenant TEC, así que su id no sale de él.
/// </summary>
/// <param name="ConsentimientoId">El que se muestra: revocarlo (<c>RevocarConsentimientoLecturaCommand</c>) exige este id
/// y no «el vigente», para que una petición hecha sobre C1 no revoque un C2 concedido después (E13).</param>
/// <param name="OtorgadoPor">Nombre visible de quien lo dio, si es alcanzable desde el Tenant activo; null si no.</param>
public sealed record ConsentimientoVigenteDto(Guid ConsentimientoId, DateTime OtorgadoEnUtc, string VersionTexto, string? OtorgadoPor);

/// <param name="Estado">El estado del contrato tal y como lo guarda la base, salvo que un Activo o un Suspendido con cierre
/// real llega como «Finalizado» (<see cref="ObtenerQuienLeeQueryHandler.EstadoMostrado"/>); la pantalla no lo muestra en crudo.</param>
/// <param name="EnVigor">Si el contrato en vigor cuenta hoy para la lectura por una Participación vigente vinculada al Tenant TEC
/// (<see cref="ILectorContratosVinculadosTec.ContratosConParticipacionVigenteAsync"/>).
/// Una Participación Activa futura permite listar el contrato con false antes del inicio.</param>
public sealed record ContratoQuienLeeDto(
    Guid ContratoAccesoId, Guid CentroId, string? CentroNombre, string Estado, DateOnly FechaInicio, DateOnly? FechaFin, bool EnVigor);

/// <summary>Un Tenant TCE con contrato visible, relación propia o revocación vigente, visto desde el Tenant TEC.</summary>
/// <param name="Nombre">Razón social de la Empresa propia única del Tenant TCE. Sin Empresa propia única o sin contrato visible
/// llega null y la pantalla distingue la fila por las fechas propias del Tenant TEC.</param>
/// <param name="RevocadaEnUtc">Desde cuándo tiene la lectura revocada; null si no tiene una revocación vigente. Se conserva
/// aparte de <paramref name="Estado"/> para poder restablecerla.</param>
/// <param name="TrabajadoresAsignados">Trabajadores distintos, ni eliminados ni anonimizados, con una asignación vigente y Confirmada a un
/// contrato vinculado que cuenta hoy para la lectura (<see cref="ContratoQuienLeeDto.EnVigor"/>) y a su mismo Centro (C4): los únicos
/// cuyos Documentos lee o leería.</param>
/// <param name="UltimaLecturaUtc">La última lectura de una persona en el Tenant TEC, sin las pasadas de Sistema.</param>
/// <param name="Estado">Si lee hoy y, si no, el primer motivo.</param>
/// <param name="RevocacionId">Identifica la revocación vista para restablecer solo esa fila.</param>
/// <param name="ConfirmadaEnUtc">Fecha de la confirmación vigente del Tenant TCE por el Tenant TEC, si la hay.</param>
public sealed record TenantTceQuienLeeDto(
    Guid TenantTceId,
    string? Nombre,
    DateTime? RevocadaEnUtc,
    EstadoConfirmacionPar Confirmacion,
    int TrabajadoresAsignados,
    DateTime? UltimaLecturaUtc,
    IReadOnlyList<ContratoQuienLeeDto> Contratos,
    EstadoLecturaTenantTce Estado,
    Guid? RevocacionId = null,
    DateTime? ConfirmadaEnUtc = null);

public sealed record CursorAperturas(DateTime MomentoUtc, Guid AccesoId);

/// <summary>Sin opciones se devuelve solo la página del registro, sin recalcular el panorama.</summary>
public sealed record FiltroAperturas(
    Guid TenantLectorId, Guid? DocumentoId = null, DateOnly? Desde = null, DateOnly? Hasta = null,
    CursorAperturas? DespuesDe = null, bool IncluirOpciones = true);

public sealed record AperturaDocumentoDto(Guid DocumentoId, DateTime MomentoUtc, Guid AccesoId);

/// <summary>Incluye los documentos de todo el selector o, sin opciones, solo los de la página.</summary>
public sealed record RegistroAperturasDto(
    IReadOnlyList<DocumentoDelRegistroTec> Documentos, IReadOnlyList<AperturaDocumentoDto> Aperturas, CursorAperturas? Siguiente);

/// <param name="Consentimiento">El consentimiento sin revocar; null si no hay ninguno.</param>
/// <param name="TieneCuentaPropiaAdministradora">Cuenta activa con rol Administrador del propio Tenant TEC (B9-2).</param>
/// <param name="Autorizante">Empresa propia única para el texto. Si hay varias, se ofrecen las opciones sin preseleccionar ninguna.</param>
/// <param name="DatosEmpresaIncompletos">La concesión está abierta para la cuenta, pero falta identificar alguna Empresa propia.</param>
public sealed record QuienLeeDto(
    ConsentimientoVigenteDto? Consentimiento, IReadOnlyList<TenantTceQuienLeeDto> TenantsTce, bool TieneCuentaPropiaAdministradora,
    EmpresaAutorizanteTec? Autorizante = null, bool DatosEmpresaIncompletos = false)
{
    public IReadOnlyList<EmpresaAutorizanteTec> OpcionesAutorizantes { get; init; } = [];
    public bool PuedeConceder => Autorizante is not null || OpcionesAutorizantes.Count > 0;
    public EmpresaAutorizanteTec? EmpresaAutorizada { get; init; }
    public RegistroAperturasDto? Registro { get; init; }
}

/// <summary>
/// Panorama de «Quién lee mis documentos» del Tenant TEC (B-09b): su consentimiento único y, por cada Tenant TCE con un
/// contrato visible o cuya lectura puede revocar o restablecer incluso sin contrato visible,
/// su nombre, su estado de lectura efectivo, su revocación, la confirmación del par, sus contratos, sus Trabajadores
/// asignados y su última lectura. Solo filas del Tenant activo (filtro de Tenant y RLS) más lo que da
/// <see cref="ILectorContratosVinculadosTec"/>. Con ParticipanteTec y rol efectivo Administrador se puede leer el
/// panorama. El registro de aperturas y las acciones requieren cuenta administradora del propio Tenant TEC.
/// Los comandos comprueban su propia autoridad.
/// Con SoloEntrega solo se consultan los datos necesarios para determinar la lectura vigente por contrato.
/// No se proyectan acciones, nombres de usuarios, recuentos de Trabajadores, últimas lecturas ni aperturas.
/// </summary>
[AreaDelEncargo("AutorizacionesLectura")]
public record ObtenerQuienLeeQuery(bool SoloEntrega = false) : IRequest<QuienLeeDto?>
{
    public FiltroAperturas? Registro { get; init; }
}

public class ObtenerQuienLeeQueryHandler(
    IConsentimientoLecturaQueryContext contexto,
    ILectorContratosVinculadosTec contratosVinculados,
    ITrabajadoresQueryContext trabajadores,
    IDirectorioUsuariosService directorioUsuarios,
    ICurrentUserService currentUserService,
    IAutorizacionInbound autorizacionInbound,
    ITenantActual tenantActual,
    IAdministradorDelTenantPropietario administradorDelTenant,
    DisponibilidadAutorizacionUnica? publicacion = null)
    : IRequestHandler<ObtenerQuienLeeQuery, QuienLeeDto?>
{
    private const string EstadoActivo = "Activo";
    private const string EstadoFinalizado = "Finalizado";
    private const string EstadoSuspendido = "Suspendido";

    public async Task<QuienLeeDto?> Handle(ObtenerQuienLeeQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ParticipanteTec, cancellationToken))
            return null;

        if (!await AutorizacionLecturaAutoridad.EsAdministradorAsync(currentUserService))
            return null;

        var consultaConsentimiento = contexto.ConsentimientosLecturaDocumental
            .Where(c => c.RevocadoEnUtc == null)
            .Select(c => new { c.Id, c.OtorgadoEnUtc, c.VersionTexto, c.OtorgadoPorUsuarioId, c.EmpresaPropiaElegidaId });
        var consentimiento = request.SoloEntrega ? await consultaConsentimiento.FirstOrDefaultAsync(cancellationToken) : null;
        if (request.SoloEntrega && request.Registro is null && consentimiento is null)
            return new QuienLeeDto(null, [], false);

        var contratos = await contratosVinculados.ContratosVinculadosAsync(cancellationToken);
        var revocaciones = await contexto.RevocacionesLecturaTenantTce
            .Where(r => r.RestablecidaEnUtc == null)
            .Select(r => new { r.Id, r.TenantTceId, r.RevocadaEnUtc })
            .ToListAsync(cancellationToken);

        // El panorama y cada página del registro comparten el mismo conjunto de Tenants TCE.
        var conRelacionPropia = request.SoloEntrega ? [] : await contexto.TenantsTceConRelacionPropia().ToListAsync(cancellationToken);
        var idsTenantsTce = contratos.Select(c => c.TenantTceId)
            .Union(revocaciones.Select(r => r.TenantTceId))
            .Union(conRelacionPropia);

        // Proyección de B9-2 para las dos pantallas. El rol efectivo también puede venir de un Operador CAE externo.
        var tieneCuentaPropiaAdministradora = !request.SoloEntrega && await AutorizacionLecturaAutoridad.EsAdministradorConCuentaPropiaAsync(
            currentUserService, tenantActual, administradorDelTenant, cancellationToken);

        RegistroAperturasDto? registro = null;
        if (request.Registro is { } filtro)
        {
            if (!tieneCuentaPropiaAdministradora || !idsTenantsTce.Contains(filtro.TenantLectorId))
                return null;

            registro = await ObtenerAperturasAsync(filtro, cancellationToken);
            if (!filtro.IncluirOpciones)
                return new QuienLeeDto(null, [], tieneCuentaPropiaAdministradora) { Registro = registro };
        }

        consentimiento ??= await consultaConsentimiento.FirstOrDefaultAsync(cancellationToken);

        // La lista incluye Participaciones futuras. La segunda consulta exige que tanto la Participación como
        // el contrato estén en vigor para la lectura efectiva del Tenant TCE.
        var conParticipacionVigente = await contratosVinculados.ContratosConParticipacionVigenteAsync(cancellationToken);
        bool CuentaHoy(ContratoVinculadoTecDto c) => conParticipacionVigente.Contains(c.ContratoAccesoId);
        var contratosEnVigor = contratos
            .Where(CuentaHoy)
            .Select(c => (c.TenantTceId, c.ContratoAccesoId, c.CentroId))
            .ToHashSet();

        var confirmaciones = await contexto.ConfirmacionesTenantTce
            .Where(c => c.SustituidaEnUtc == null)
            .Select(c => new { c.TenantTceId, c.Estado, c.DecididaEnUtc })
            .ToListAsync(cancellationToken);

        // C4: solo una asignación Confirmada por el Tenant TCE le da lectura; una pendiente o rechazada no cuenta aquí.
        var asignaciones = request.SoloEntrega ? [] : await contexto.AsignacionesTrabajadorContratoAcceso.SinCierreEfectivo()
            .Where(a => a.RetiradaEnUtc == null && a.Estado == EstadoAsignacionTrabajadorContrato.Confirmada)
            .Select(a => new { a.TenantTceId, a.ContratoAccesoId, a.CentroId, a.TrabajadorId })
            .ToListAsync(cancellationToken);

        // C4: un Trabajador eliminado o anonimizado no se lee aunque su asignación siga vigente.
        var asignados = asignaciones.Select(a => a.TrabajadorId).Distinct().ToList();
        var trabajadoresLegibles = request.SoloEntrega ? [] : (await trabajadores.Trabajadores
                .Where(t => asignados.Contains(t.Id) && !t.EstaEliminado && t.AnonimizadoEnUtc == null)
                .Select(t => t.Id)
                .ToListAsync(cancellationToken))
            .ToHashSet();

        var ultimas = request.SoloEntrega ? [] : await contexto.AccesosLecturaInbound
            .Where(a => a.Tipo != TipoAccesoLecturaInbound.IndicePendientes && a.Tipo != TipoAccesoLecturaInbound.EntregasSinDecidir)
            .GroupBy(a => a.TenantLectorId)
            .Select(g => new { TenantTceId = g.Key, Ultima = g.Max(a => a.MomentoUtc) })
            .ToListAsync(cancellationToken);

        string? otorgadoPor = null;
        if (!request.SoloEntrega && consentimiento is not null)
        {
            var nombres = await directorioUsuarios.ObtenerNombresVisiblesAsync([consentimiento.OtorgadoPorUsuarioId], cancellationToken);
            otorgadoPor = nombres.GetValueOrDefault(consentimiento.OtorgadoPorUsuarioId);
        }

        var tenantsTce = idsTenantsTce
            .Select(tenantTceId =>
            {
                var suyos = contratos.Where(c => c.TenantTceId == tenantTceId).ToList();
                var revocacion = revocaciones.FirstOrDefault(r => r.TenantTceId == tenantTceId);
                var decision = confirmaciones.FirstOrDefault(c => c.TenantTceId == tenantTceId);
                var confirmacion = decision switch
                {
                    null => EstadoConfirmacionPar.SinDecidir,
                    { Estado: EstadoConfirmacionTenantTce.Confirmado } => EstadoConfirmacionPar.Confirmado,
                    _ => EstadoConfirmacionPar.Rechazado,
                };
                var trabajadoresAsignados = asignaciones
                    .Where(a => a.TenantTceId == tenantTceId
                                && contratosEnVigor.Contains((a.TenantTceId, a.ContratoAccesoId, a.CentroId))
                                && trabajadoresLegibles.Contains(a.TrabajadorId))
                    .Select(a => a.TrabajadorId)
                    .Distinct()
                    .Count();
                return new TenantTceQuienLeeDto(
                    tenantTceId,
                    suyos.Select(c => c.NombreTce).FirstOrDefault(n => n is not null),
                    revocacion?.RevocadaEnUtc,
                    confirmacion,
                    trabajadoresAsignados,
                    ultimas.FirstOrDefault(u => u.TenantTceId == tenantTceId)?.Ultima,
                    suyos
                        .OrderBy(c => c.FechaInicio).ThenBy(c => c.ContratoAccesoId)
                        .Select(c => new ContratoQuienLeeDto(
                            c.ContratoAccesoId, c.CentroId, c.CentroNombre, EstadoMostrado(c), c.FechaInicio, c.FechaFin, CuentaHoy(c)))
                        .ToList(),
                    EstadoDeLectura(
                        revocacion is not null, confirmacion, suyos.Any(CuentaHoy), consentimiento is not null),
                    revocacion?.Id,
                    decision is { Estado: EstadoConfirmacionTenantTce.Confirmado } ? decision.DecididaEnUtc : null);
            })
            .OrderBy(t => t.Nombre is null).ThenBy(t => t.Nombre, StringComparer.CurrentCulture).ThenBy(t => t.TenantTceId)
            .ToList();

        var concesionAbierta = tieneCuentaPropiaAdministradora && consentimiento is null && publicacion?.Disponible == true;
        EmpresaAutorizanteTec? autorizante = null;
        IReadOnlyList<EmpresaAutorizanteTec> opciones = [];
        if (concesionAbierta)
            (autorizante, opciones) = await EmpresaAutorizanteTec.ConsultarAsync(contexto, cancellationToken);

        EmpresaAutorizanteTec? autorizada = null;
        if (tieneCuentaPropiaAdministradora && consentimiento?.EmpresaPropiaElegidaId is { } elegida)
        {
            var propias = await contexto.EmpresasAutorizantes.ToListAsync(cancellationToken);
            autorizada = propias.SingleOrDefault(e => e.EmpresaId == elegida);
        }

        return new QuienLeeDto(
            consentimiento is null ? null : new ConsentimientoVigenteDto(consentimiento.Id, consentimiento.OtorgadoEnUtc, consentimiento.VersionTexto, otorgadoPor),
            tenantsTce, tieneCuentaPropiaAdministradora, autorizante, DatosEmpresaIncompletos: concesionAbierta && autorizante is null && opciones.Count == 0)
        {
            OpcionesAutorizantes = opciones,
            EmpresaAutorizada = autorizada,
            Registro = registro,
        };
    }

    private async Task<RegistroAperturasDto> ObtenerAperturasAsync(FiltroAperturas filtro, CancellationToken ct)
    {
        const int tamanoPagina = 20;
        var delLector = contexto.AccesosLecturaInbound.Where(a => a.TenantLectorId == filtro.TenantLectorId
            && a.Tipo == TipoAccesoLecturaInbound.Apertura && a.DocumentoId != null);

        var aperturas = delLector;
        if (filtro.DocumentoId is { } documentoId)
            aperturas = aperturas.Where(a => a.DocumentoId == documentoId);
        if (filtro.Desde is { } desde)
        {
            var inicio = DiaDeNegocio.InicioEnUtc(desde);
            aperturas = aperturas.Where(a => a.MomentoUtc >= inicio);
        }
        if (filtro.Hasta is { } hasta && hasta < DateOnly.MaxValue)
        {
            var fin = DiaDeNegocio.InicioEnUtc(hasta.AddDays(1));
            aperturas = aperturas.Where(a => a.MomentoUtc < fin);
        }
        if (filtro.DespuesDe is { } cursor)
            aperturas = aperturas.Where(a => a.MomentoUtc < cursor.MomentoUtc
                || (a.MomentoUtc == cursor.MomentoUtc && a.Id.CompareTo(cursor.AccesoId) < 0));

        var filas = await aperturas.OrderByDescending(a => a.MomentoUtc).ThenByDescending(a => a.Id)
            .Select(a => new AperturaDocumentoDto(a.DocumentoId!.Value, a.MomentoUtc, a.Id))
            .Take(tamanoPagina + 1).ToListAsync(ct);
        CursorAperturas? siguiente = null;
        if (filas.Count > tamanoPagina)
        {
            filas.RemoveAt(tamanoPagina);
            siguiente = new CursorAperturas(filas[^1].MomentoUtc, filas[^1].AccesoId);
        }

        // El selector abarca todas las páginas y fechas. Una baja del Documento no borra la traza.
        var ids = filtro.IncluirOpciones
            ? await delLector.Select(a => a.DocumentoId!.Value).Distinct().OrderBy(id => id).ToListAsync(ct)
            : filas.Select(a => a.DocumentoId).Distinct().ToList();
        var visibles = await contexto.DocumentosDelRegistro.Where(d => ids.Contains(d.DocumentoId))
            .ToDictionaryAsync(d => d.DocumentoId, ct);
        var documentos = ids.Select(id => visibles.GetValueOrDefault(id) ?? new DocumentoDelRegistroTec { DocumentoId = id })
            .ToList();
        return new RegistroAperturasDto(documentos, filas, siguiente);
    }

    /// <summary>
    /// El estado que ve el Tenant TEC: el de la columna, salvo un Activo o un Suspendido con cierre real, que es Finalizado
    /// (<c>ContratoAcceso.EstadoEfectivo</c>). El Suspendido con cierre real es el contrato suspendido que el Tenant TCE
    /// finalizó (DECISION_LOG 2026-12-06): conserva la columna en Suspendido para no dar acceso, pero ya no está suspendido.
    /// </summary>
    internal static string EstadoMostrado(ContratoVinculadoTecDto contrato) =>
        contrato.FechaCierreReal is not null && contrato.Estado is EstadoActivo or EstadoSuspendido
            ? EstadoFinalizado
            : contrato.Estado;

    /// <summary>La precedencia de <see cref="EstadoLecturaTenantTce"/>: el primer motivo que impide leer.</summary>
    internal static EstadoLecturaTenantTce EstadoDeLectura(
        bool revocadaPorTi, EstadoConfirmacionPar confirmacion, bool algunContratoEnVigor, bool hayConsentimiento) =>
        revocadaPorTi ? EstadoLecturaTenantTce.RevocadaPorTi
        : confirmacion == EstadoConfirmacionPar.SinDecidir ? EstadoLecturaTenantTce.SinConfirmar
        : confirmacion == EstadoConfirmacionPar.Rechazado ? EstadoLecturaTenantTce.Rechazado
        : !algunContratoEnVigor ? EstadoLecturaTenantTce.SinContratoEnVigor
        : !hayConsentimiento ? EstadoLecturaTenantTce.SinConsentimiento
        : EstadoLecturaTenantTce.Lee;
}
