using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ControlAcceso;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.AccesoFisico.Comprobar;

/// <summary>El resultado de comprobar una credencial en un Centro (tarjeta 41).</summary>
public enum ResultadoComprobacionCredencial
{
    /// <summary>
    /// Firma alterada, <c>kid</c> desconocido, serie antigua, fecha máxima vencida, Centro que el token no cubre, credencial
    /// revocada o caducada, o de otro Tenant TCE: todo responde igual y sin ningún dato, para no revelar si la credencial existe
    /// ni por qué no vale.
    /// </summary>
    CredencialNoValida = 0,

    Autorizado = 1,

    /// <summary>Puede entrar: lo que bloquea está vencido dentro de su tolerancia (Q-10).</summary>
    AutorizadoEnTolerancia = 2,

    NoAutorizado = 3,
}

/// <summary>
/// El estado de un requisito pendiente (decisión D-1). Solo lo que se sabe en el Tenant TCE: «sin documento validado» no distingue
/// entre no aportado y pendiente de validar, porque lo pendiente vive todavía en el Tenant de la Empresa contratista.
/// </summary>
public enum EstadoRequisitoPendiente
{
    SinDocumentoValidado = 1,
    Rechazado = 2,
    Vencido = 3,
    SinFechaDeVencimiento = 4,
    EnTolerancia = 5,

    /// <summary>Solo en la proyección completa: un requisito que revela salud y no se acredita (art. 9 RGPD), sin fecha.</summary>
    NoAcreditado = 6,
}

/// <summary>
/// Un requisito que bloquea y no está en Apto. Con <paramref name="ConsulteACoordinacion"/> (portería y requisito que revela salud)
/// no lleva nombre, sujeto, estado ni fecha: la pantalla muestra solo «Acceso denegado, consulte a coordinación».
/// </summary>
public record RequisitoPendienteDto(
    string? Requisito,
    SujetoDelRequisitoInbound? SujetoDelRequisito,
    EstadoRequisitoPendiente? Estado,
    DateOnly? FechaVencimiento,
    bool ConsulteACoordinacion);

/// <summary>
/// La respuesta de <see cref="ComprobarCredencialQuery"/>. Con <see cref="ResultadoComprobacionCredencial.CredencialNoValida"/>, siempre
/// <see cref="NoValida"/>: ningún campo distingue un caso de otro.
/// </summary>
/// <param name="DocumentoIdentidad">En la proyección de portería, el DNI parcial (<see cref="DniParcialAptosHoy"/>).</param>
/// <param name="FechaMaxima">La fecha máxima que el token firmado da a este Centro.</param>
/// <param name="TrabajadorId">Solo en la proyección completa.</param>
/// <param name="ContratoAccesoId">Solo en la proyección completa: el contrato de donde sale el estado.</param>
public record ComprobacionCredencialDto(
    ResultadoComprobacionCredencial Resultado,
    bool ProyeccionCompleta,
    string? Nombre,
    string? DocumentoIdentidad,
    Guid? EmpresaContratistaId,
    string? EmpresaContratista,
    DateOnly? FechaMaxima,
    IReadOnlyList<RequisitoPendienteDto> RequisitosPendientes,
    Guid? TrabajadorId = null,
    Guid? ContratoAccesoId = null)
{
    public static ComprobacionCredencialDto NoValida { get; } =
        new(ResultadoComprobacionCredencial.CredencialNoValida, false, null, null, null, null, null, []);
}

/// <summary>
/// Comprueba en el Centro la credencial QR de un Trabajador (AF-05b del plan de control de acceso físico). <b>No escribe nada</b>
/// (O6): ni bitácora, ni auditoría por lectura, ni cambios en la credencial; registrar la entrada es AF-06.
/// </summary>
[AreaDelEncargo("ContratosAcceso")]
public record ComprobarCredencialQuery(string? Token, Guid CentroId) : IRequest<Result<ComprobacionCredencialDto>>;

/// <summary>
/// <para>
/// <b>Autorización.</b> Primero <see cref="CapacidadInbound.ControlarAcceso"/>. Con <see cref="CapacidadInbound.ValidarInbound"/> (el
/// Gestor CAE) la proyección completa, si el Centro está en su alcance; sin ella (el rol «Control de acceso»), la proyección de
/// portería y solo en un Centro que el Gestor CAE le asignó (<see cref="UsuarioControlAccesoCentro"/>). Sin capacidad, con un Centro
/// fuera de alcance o no asignado, la misma denegación, antes de mirar el token: la respuesta no dice nada de la credencial.
/// </para>
/// <para>
/// <b>Credencial.</b> La firma la verifica <see cref="IFirmanteCredencialAcceso"/>; después se lee la credencial por su id en el
/// Tenant TCE activo, de la base y sin seguimiento (RLS y filtro de Tenant: la de otro Tenant TCE no se encuentra; una revocada
/// desde otra sesión se ve revocada aunque el contexto del circuito ya la tuviera) y vale solo Emitida, con la serie vigente y
/// con este Centro en el token y su fecha máxima sin vencer (<see cref="CredencialVerificada.Admite"/>). Si no,
/// <see cref="ComprobacionCredencialDto.NoValida"/>.
/// </para>
/// <para>
/// <b>Veredicto.</b> El de <see cref="EvaluadorAptitudInbound"/>, el mismo cálculo que «Aptos hoy», recalculado en cada lectura
/// (P-3) y leído sin seguimiento (un rechazo hecho desde otra sesión se ve en la comprobación siguiente), con sus huecos declarados. Un Trabajador sin evidencia en un contrato que cuente hoy en el Centro (o de otro Tenant TEC
/// que el de la credencial) es No autorizado, sin requisitos. La identidad (nombre y documento) es la instantánea de la credencial,
/// la del carné que la portería compara con el documento del Trabajador.
/// </para>
/// <para>
/// <b>Alcance.</b> La proyección completa evalúa con la cartera del Gestor CAE, como «Aptos hoy». La portería no tiene cartera (su
/// alcance de datos es ninguno): la acota el Centro asignado, y entran todos los contratos que cuentan en ese Centro del Tenant TCE
/// (<see cref="AlcanceEvaluacionAptitud.CentroAsignadoALaPorteria"/>). Hueco declarado: si la cartera del Gestor CAE no ve el
/// Cliente empresarial de un contrato del Centro, ese contrato no entra en su evaluación (ni su estado, ni su «No apto», ni las
/// exigencias de su Cliente empresarial) y los dos veredictos pueden divergir en ambas direcciones: el de la proyección completa
/// puede ser más favorable o menos favorable que el de la portería (por ejemplo, No autorizado frente a Autorizado si falta el apto
/// de ese contrato, o Autorizado frente a No autorizado o Autorizado en tolerancia si falta su estado menos favorable o su «No
/// apto»). Hoy el supuesto no se da, porque el contrato nace con el Cliente empresarial del Centro y los Centros visibles salen de
/// los Clientes visibles.
/// </para>
/// <para>
/// <b>Proyecciones (D-1).</b> La portería ve nombre, DNI parcial, Empresa contratista (la del contrato que da el estado y los
/// pendientes), fecha máxima, resultado y los requisitos pendientes con su estado y fecha; los que revelan salud (art. 9 RGPD) salen
/// en una sola entrada genérica al final, sin nombre, sujeto, estado ni fecha. La proyección completa
/// lleva además el documento entero, el Trabajador, el contrato y el nombre de los requisitos de salud, con
/// <see cref="EstadoRequisitoPendiente.NoAcreditado"/> y sin fecha.
/// </para>
/// </summary>
public class ComprobarCredencialQueryHandler(
    IFirmanteCredencialAcceso firmante,
    ICredencialAccesoRepository credenciales,
    IUsuarioControlAccesoCentroRepository centrosAsignados,
    IContratosAccesoQueryContext contratosContext,
    IEvidenciasInboundQueryContext evidenciasContext,
    IPlantillasRequisitosQueryContext plantillasContext,
    ITiposDocumentoQueryContext tiposContext,
    IEmpresasQueryContext empresasContext,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUser,
    IAutorizacionInbound autorizacionInbound)
    : IRequestHandler<ComprobarCredencialQuery, Result<ComprobacionCredencialDto>>
{
    /// <summary>Muy por encima de un token con el tope de Centros de D-8; más largo no se intenta verificar.</summary>
    private const int LongitudMaximaToken = 4096;

    public async Task<Result<ComprobacionCredencialDto>> Handle(ComprobarCredencialQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ControlarAcceso, cancellationToken))
            return Result.Fallo<ComprobacionCredencialDto>(AutorizacionInboundErrores.SinCapacidad);

        var completa = await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken);
        if (!await PuedeOperarElCentroAsync(request.CentroId, completa, cancellationToken))
            return Result.Fallo<ComprobacionCredencialDto>(AutorizacionInboundErrores.SinCapacidad);

        var verificada = request.Token is { Length: > 0 and <= LongitudMaximaToken } token ? firmante.Verificar(token) : null;
        if (verificada is null)
            return Result.Exito(ComprobacionCredencialDto.NoValida);

        var hoy = DiaDeNegocio.Hoy();
        var credencial = await credenciales.ObtenerParaComprobarAsync(verificada.CredencialId, cancellationToken);
        if (credencial is not { Estado: EstadoCredencialAcceso.Emitida }
            || !verificada.Admite(request.CentroId, hoy, credencial.Serie))
            return Result.Exito(ComprobacionCredencialDto.NoValida);

        var fechaMaxima = verificada.Centros.Where(c => c.CentroId == request.CentroId).Max(c => c.FechaMaxima);
        var evaluador = new EvaluadorAptitudInbound(contratosContext, evidenciasContext, plantillasContext, tiposContext, alcanceDatos);
        // La portería no tiene cartera (su alcance de datos es ninguno): la acota el Centro asignado, ya comprobado arriba.
        var evaluacion = await evaluador.EvaluarAsync(
            request.CentroId, credencial.TrabajadorOrigenId, cancellationToken,
            completa ? AlcanceEvaluacionAptitud.CarteraDelActor : AlcanceEvaluacionAptitud.CentroAsignadoALaPorteria);
        // El Trabajador es el de la credencial solo si el contrato que da su estado es con el mismo Tenant TEC.
        var aptitud = evaluacion.Trabajadores.SingleOrDefault(t => t.Dto.TrabajadorId == credencial.TrabajadorOrigenId
            && evaluacion.ContratosPorId.TryGetValue(t.Dto.ContratoAccesoId, out var contrato)
            && contrato.TenantContratistaId == credencial.TenantOrigenId);

        var documento = completa ? credencial.SujetoDocumentoIdentidad : DniParcialAptosHoy.Enmascarar(credencial.SujetoDocumentoIdentidad);
        if (aptitud is null)
        {
            return Result.Exito(new ComprobacionCredencialDto(
                ResultadoComprobacionCredencial.NoAutorizado, completa, credencial.SujetoNombre, documento, null, null, fechaMaxima, [],
                completa ? credencial.TrabajadorOrigenId : null));
        }

        // La Empresa contratista es la del contrato que da el estado y los pendientes, en las dos proyecciones.
        var empresaId = aptitud.Dto.EmpresaContratistaId;
        var empresa = await empresasContext.Empresas
            .Where(e => e.Id == empresaId)
            .Select(e => e.RazonSocial)
            .FirstOrDefaultAsync(cancellationToken);

        return Result.Exito(new ComprobacionCredencialDto(
            Resultado(aptitud.Dto.Estado), completa, credencial.SujetoNombre, documento, empresaId, empresa, fechaMaxima,
            completa ? Completos(aptitud.Pendientes) : DePorteria(aptitud.Pendientes),
            completa ? credencial.TrabajadorOrigenId : null,
            completa ? aptitud.Dto.ContratoAccesoId : null));
    }

    private async Task<bool> PuedeOperarElCentroAsync(Guid centroId, bool completa, CancellationToken cancellationToken)
    {
        if (completa)
            return await alcanceDatos.CentroVisibleAsync(centroId, cancellationToken);

        if (await currentUser.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
            return false;
        var asignados = await centrosAsignados.ObtenerDeUsuarioAsync(usuarioId, cancellationToken);
        return asignados.Any(a => a.CentroId == centroId);
    }

    private static ResultadoComprobacionCredencial Resultado(EstadoAptitudInbound estado) => estado switch
    {
        EstadoAptitudInbound.Apto => ResultadoComprobacionCredencial.Autorizado,
        EstadoAptitudInbound.EnTolerancia => ResultadoComprobacionCredencial.AutorizadoEnTolerancia,
        _ => ResultadoComprobacionCredencial.NoAutorizado,
    };

    /// <summary>
    /// D-1: los requisitos con su estado; los que revelan salud, en una sola entrada genérica (ni cuántos son, ni cuál, ni su estado),
    /// siempre al final: en el lugar del primero, su posición en el orden por nombre delataría cuál es.
    /// </summary>
    private static List<RequisitoPendienteDto> DePorteria(IReadOnlyList<RequisitoPendienteEvaluado> pendientes)
    {
        var lista = pendientes
            .Where(p => !p.RevelaSalud)
            .Select(p => new RequisitoPendienteDto(p.Nombre, p.Sujeto, Estado(p), p.Vencimiento, false))
            .ToList();
        if (pendientes.Any(p => p.RevelaSalud))
            lista.Add(new RequisitoPendienteDto(null, null, null, null, ConsulteACoordinacion: true));
        return lista;
    }

    private static List<RequisitoPendienteDto> Completos(IReadOnlyList<RequisitoPendienteEvaluado> pendientes) =>
        pendientes
            .Select(p => new RequisitoPendienteDto(
                p.Nombre, p.Sujeto, p.RevelaSalud ? EstadoRequisitoPendiente.NoAcreditado : Estado(p),
                p.RevelaSalud ? null : p.Vencimiento, false))
            .ToList();

    private static EstadoRequisitoPendiente Estado(RequisitoPendienteEvaluado pendiente) =>
        pendiente.Estado == EstadoAptitudInbound.EnTolerancia
            ? EstadoRequisitoPendiente.EnTolerancia
            : pendiente.Causa switch
            {
                CausaNoAptitudInbound.Vencido => EstadoRequisitoPendiente.Vencido,
                CausaNoAptitudInbound.SinFechaDeVencimiento => EstadoRequisitoPendiente.SinFechaDeVencimiento,
                CausaNoAptitudInbound.SinDocumentoValidado when pendiente.HayRechazada => EstadoRequisitoPendiente.Rechazado,
                CausaNoAptitudInbound.SinDocumentoValidado => EstadoRequisitoPendiente.SinDocumentoValidado,
                _ => EstadoRequisitoPendiente.NoAcreditado,
            };
}
