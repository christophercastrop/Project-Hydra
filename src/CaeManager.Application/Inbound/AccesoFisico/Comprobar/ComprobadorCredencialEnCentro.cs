using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ControlAcceso;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.AccesoFisico.Comprobar;

/// <summary>
/// La comprobación de AF-05b antes de proyectarla: quién puede operar el Centro y qué veredicto tiene la credencial. La comparten
/// <see cref="ComprobarCredencialQuery"/> y el registro de entrada y salida (AF-06b), para que la portería registre con el mismo
/// cálculo con el que comprobó. Las reglas están descritas en <see cref="ComprobarCredencialQueryHandler"/>. Una excepción, solo
/// para la salida (D-4, DI-4 y la decisión del 2026-11-25): <see cref="ComprobarParaSalidaAsync"/> admite además la credencial que
/// no vale para entrar, si quien llama encuentra la entrada abierta de esa misma credencial en el Centro.
/// </summary>
internal sealed class ComprobadorCredencialEnCentro(
    IFirmanteCredencialAcceso firmante,
    ICredencialAccesoRepository credenciales,
    IUsuarioControlAccesoCentroRepository centrosAsignados,
    IContratosAccesoQueryContext contratosContext,
    IEvidenciasInboundQueryContext evidenciasContext,
    IPlantillasRequisitosQueryContext plantillasContext,
    ITiposDocumentoQueryContext tiposContext,
    ICentrosQueryContext centrosContext,
    IAlcanceDatosService alcanceDatos,
    ICurrentUserService currentUser,
    IAutorizacionInbound autorizacionInbound)
{
    /// <summary>Muy por encima de un token con el tope de Centros de D-8; más largo no se intenta verificar.</summary>
    private const int LongitudMaximaToken = 4096;

    /// <summary>
    /// <c>null</c> sin <see cref="CapacidadInbound.ControlarAcceso"/> o con el Centro fuera de alcance o no asignado. Si puede, si la
    /// proyección es la completa (con <see cref="CapacidadInbound.ValidarInbound"/>, el Centro en su alcance de cartera) o la de
    /// portería (el Centro asignado por <see cref="UsuarioControlAccesoCentro"/>).
    /// </summary>
    internal async Task<bool?> PuedeOperarAsync(Guid centroId, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.ControlarAcceso, cancellationToken))
            return null;

        var completa = await autorizacionInbound.TieneAsync(CapacidadInbound.ValidarInbound, cancellationToken);
        return await PuedeOperarElCentroAsync(centroId, completa, cancellationToken) ? completa : null;
    }

    /// <summary>
    /// La credencial que firma el token, sin mirar la base, la fecha ni el Centro; <c>null</c> si no es un token firmado. Basta
    /// para saber si un reintento con la misma clave es de la misma credencial, también si el token caducó entre medias.
    /// </summary>
    internal Guid? CredencialDelToken(string? token) => Verificar(token)?.CredencialId;

    private CredencialVerificada? Verificar(string? token) =>
        token is { Length: > 0 and <= LongitudMaximaToken } t ? firmante.Verificar(t) : null;

    /// <summary>
    /// La credencial que firma el token, leída del Tenant TCE activo (RLS y filtro de Tenant), sin mirar su estado, la fecha ni
    /// el Centro; <c>null</c> si el token no está firmado o la credencial no está en este Tenant. El registro la usa solo para
    /// saber a quién serializa (<see cref="IRegistroAccesoRepository.BloquearDelTrabajadorEnCentroAsync"/>); la comprobación
    /// se hace después, dentro del cerrojo.
    /// </summary>
    internal async Task<CredencialAcceso?> CredencialDelTenantAsync(string? token, CancellationToken cancellationToken) =>
        Verificar(token) is { } verificada
            ? await credenciales.ObtenerParaComprobarAsync(verificada.CredencialId, cancellationToken)
            : null;

    /// <summary>
    /// <c>null</c> si la credencial no vale en el Centro el día <paramref name="hoy"/>; si vale, la credencial y su aptitud
    /// evaluada. Todos los predicados de vigencia (fecha máxima del token, contratos, participaciones y evidencias) se miran ese
    /// mismo día: quien registra lo saca del instante con el que fecha el registro, para que no se crucen dos días.
    /// </summary>
    internal Task<CredencialComprobada?> ComprobarAsync(
        string? token, Guid centroId, bool completa, DateOnly hoy, CancellationToken cancellationToken) =>
        ComprobarAsync(token, centroId, completa, hoy, paraSalida: false, cancellationToken);

    /// <summary>
    /// Como <see cref="ComprobarAsync(string?, Guid, bool, DateOnly, CancellationToken)"/>, pero admite además la credencial que no vale
    /// para entrar (D-4, DI-4 y la decisión del 2026-11-25: quien tiene una entrada abierta siempre puede salir): firma válida
    /// con una clave vigente, la credencial en el Tenant TCE activo y el Centro en el token, aunque la credencial esté revocada o
    /// en estado Caducada, el token sea de una serie antigua o su fecha máxima haya vencido. Entonces devuelve la credencial con
    /// <see cref="CredencialComprobada.SoloSalida"/> y sin aptitud, y quien llama tiene que exigir la entrada abierta de esa
    /// misma credencial en el Centro. Nunca admite una firma alterada, un <c>kid</c> desconocido, otro Tenant TCE ni un Centro
    /// que el token no cubre. Solo la salida y la comprobación que ofrece la salida la usan; la entrada sigue con la otra.
    /// </summary>
    internal Task<CredencialComprobada?> ComprobarParaSalidaAsync(
        string? token, Guid centroId, bool completa, DateOnly hoy, CancellationToken cancellationToken) =>
        ComprobarAsync(token, centroId, completa, hoy, paraSalida: true, cancellationToken);

    private async Task<CredencialComprobada?> ComprobarAsync(
        string? token, Guid centroId, bool completa, DateOnly hoy, bool paraSalida, CancellationToken cancellationToken)
    {
        var verificada = Verificar(token);
        if (verificada is null)
            return null;

        // RLS y filtro de Tenant: la credencial de otro Tenant TCE no se encuentra, tampoco para la salida.
        var credencial = await credenciales.ObtenerParaComprobarAsync(verificada.CredencialId, cancellationToken);
        if (credencial is null)
            return null;

        if (credencial.Estado != EstadoCredencialAcceso.Emitida || !verificada.Admite(centroId, hoy, credencial.Serie))
        {
            // Sin evaluar la aptitud: la credencial no vale para entrar, y la salida queda No autorizado.
            return paraSalida && verificada.Cubre(centroId)
                ? new CredencialComprobada(credencial, FechaMaximaEn(verificada, centroId), null, null, SoloSalida: true)
                : null;
        }

        var fechaMaxima = FechaMaximaEn(verificada, centroId);
        // Un Centro dado de baja (o que no es del Tenant propietario activo: el filtro de Tenant y de baja lógica no lo
        // encuentra) no admite entradas, aunque la asignación de la portería y sus contratos sigan ahí: sin aptitud, el
        // veredicto es No autorizado. La salida de quien entró antes sigue siendo posible (D-4), con ese veredicto.
        if (!await centrosContext.Centros.AnyAsync(c => c.Id == centroId, cancellationToken))
            return new CredencialComprobada(credencial, fechaMaxima, null, null);

        var evaluador = new EvaluadorAptitudInbound(contratosContext, evidenciasContext, plantillasContext, tiposContext, alcanceDatos);
        // La portería no tiene cartera (su alcance de datos es ninguno): la acota el Centro asignado, ya comprobado antes.
        var evaluacion = await evaluador.EvaluarAsync(
            centroId, credencial.TrabajadorOrigenId, cancellationToken,
            completa ? AlcanceEvaluacionAptitud.CarteraDelActor : AlcanceEvaluacionAptitud.CentroAsignadoALaPorteria, hoy);
        // El Trabajador es el de la credencial solo si el estado lo da la participación vigente de su mismo Tenant TEC en ese
        // contrato (IN-44, parte 2c1): con la participación retirada, anulada o sin empezar no hay aptitud, aunque el contrato
        // siga vinculado con ese Tenant y otra de sus participaciones esté activa. El evaluador ya no da fila en ese caso; esta
        // comprobación, y la de que la Empresa contratista de la fila es la de esa participación, son defensa en profundidad.
        var aptitud = evaluacion.Trabajadores.SingleOrDefault(a => a.Dto.TrabajadorId == credencial.TrabajadorOrigenId
            && evaluacion.ContratosPorId.TryGetValue(a.Dto.ContratoAccesoId, out var contrato)
            && contrato.ParticipacionVigenteDe(credencial.TenantOrigenId, hoy) is { } participacion
            && participacion.EmpresaContratistaId == a.Dto.EmpresaContratistaId);

        // La participación que ampara la entrada (parte 2c2): la misma que acaba de dar la aptitud.
        var participacionId = aptitud is null
            ? null
            : evaluacion.ContratosPorId[aptitud.Dto.ContratoAccesoId].ParticipacionVigenteDe(credencial.TenantOrigenId, hoy)?.Id;

        return new CredencialComprobada(credencial, fechaMaxima, aptitud, participacionId);
    }

    private static DateOnly FechaMaximaEn(CredencialVerificada verificada, Guid centroId) =>
        verificada.Centros.Where(c => c.CentroId == centroId).Max(c => c.FechaMaxima);

    private async Task<bool> PuedeOperarElCentroAsync(Guid centroId, bool completa, CancellationToken cancellationToken)
    {
        if (completa)
            return await alcanceDatos.CentroVisibleAsync(centroId, cancellationToken);

        if (await currentUser.ObtenerUsuarioActualIdAsync() is not { } usuarioId)
            return false;
        var asignados = await centrosAsignados.ObtenerDeUsuarioAsync(usuarioId, cancellationToken);
        return asignados.Any(a => a.CentroId == centroId);
    }
}

/// <summary>
/// Una credencial válida en el Centro y su aptitud (<c>null</c>: sin evidencia en un contrato que cuente hoy allí con una
/// participación vigente de su Tenant TEC, o <paramref name="SoloSalida"/>) y, con aptitud, la participación vigente que la
/// da. Con <paramref name="SoloSalida"/> (revocada, en estado Caducada, serie antigua o token caducado) solo vale para la
/// salida, sobre la entrada abierta de esa misma credencial; sin aptitud, su resultado es No autorizado y no hay participación
/// que citar (la salida copia la de su entrada).
/// </summary>
internal sealed record CredencialComprobada(
    CredencialAcceso Credencial, DateOnly FechaMaxima, AptitudTrabajadorEvaluada? Aptitud, Guid? ParticipacionContratoAccesoId,
    bool SoloSalida = false)
{
    public ResultadoComprobacionCredencial Resultado => Aptitud?.Dto.Estado switch
    {
        EstadoAptitudInbound.Apto => ResultadoComprobacionCredencial.Autorizado,
        EstadoAptitudInbound.EnTolerancia => ResultadoComprobacionCredencial.AutorizadoEnTolerancia,
        _ => ResultadoComprobacionCredencial.NoAutorizado,
    };
}
