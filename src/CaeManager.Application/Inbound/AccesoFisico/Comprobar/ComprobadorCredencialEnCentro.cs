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

namespace CaeManager.Application.Inbound.AccesoFisico.Comprobar;

/// <summary>
/// La comprobación de AF-05b antes de proyectarla: quién puede operar el Centro y qué veredicto tiene la credencial. La comparten
/// <see cref="ComprobarCredencialQuery"/> y el registro de entrada y salida (AF-06b), para que la portería registre con el mismo
/// cálculo con el que comprobó. Las reglas están descritas en <see cref="ComprobarCredencialQueryHandler"/>. Una excepción, solo
/// para la salida (DI-4): <see cref="ComprobarParaSalidaAsync"/> admite además el token caducado.
/// </summary>
internal sealed class ComprobadorCredencialEnCentro(
    IFirmanteCredencialAcceso firmante,
    ICredencialAccesoRepository credenciales,
    IUsuarioControlAccesoCentroRepository centrosAsignados,
    IContratosAccesoQueryContext contratosContext,
    IEvidenciasInboundQueryContext evidenciasContext,
    IPlantillasRequisitosQueryContext plantillasContext,
    ITiposDocumentoQueryContext tiposContext,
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

    /// <summary><c>null</c> si la credencial no vale en el Centro hoy; si vale, la credencial y su aptitud evaluada.</summary>
    internal Task<CredencialComprobada?> ComprobarAsync(
        string? token, Guid centroId, bool completa, CancellationToken cancellationToken) =>
        ComprobarAsync(token, centroId, completa, admiteTokenCaducado: false, cancellationToken);

    /// <summary>
    /// Como <see cref="ComprobarAsync(string?, Guid, bool, CancellationToken)"/>, pero admite además el token caducado (DI-4,
    /// opción A): firma válida, credencial Emitida en el Tenant TCE activo, serie vigente y el Centro en el token, con su fecha
    /// máxima ya vencida. Entonces devuelve la credencial con <see cref="CredencialComprobada.TokenCaducado"/> y sin aptitud, y
    /// quien llama tiene que exigir la entrada abierta de esa credencial en el Centro. Solo la salida la usa; la entrada y la
    /// comprobación siguen con la otra.
    /// </summary>
    internal Task<CredencialComprobada?> ComprobarParaSalidaAsync(
        string? token, Guid centroId, bool completa, CancellationToken cancellationToken) =>
        ComprobarAsync(token, centroId, completa, admiteTokenCaducado: true, cancellationToken);

    private async Task<CredencialComprobada?> ComprobarAsync(
        string? token, Guid centroId, bool completa, bool admiteTokenCaducado, CancellationToken cancellationToken)
    {
        var verificada = Verificar(token);
        if (verificada is null)
            return null;

        var hoy = DiaDeNegocio.Hoy();
        var credencial = await credenciales.ObtenerParaComprobarAsync(verificada.CredencialId, cancellationToken);
        if (credencial is not { Estado: EstadoCredencialAcceso.Emitida })
            return null;

        if (!verificada.Admite(centroId, hoy, credencial.Serie))
        {
            // Sin evaluar la aptitud: con el token caducado la comprobación diría «no válida», y la salida queda No autorizado.
            return admiteTokenCaducado && verificada.CaducadoEn(centroId, hoy, credencial.Serie)
                ? new CredencialComprobada(credencial, FechaMaximaEn(verificada, centroId), null, null, TokenCaducado: true)
                : null;
        }

        var fechaMaxima = FechaMaximaEn(verificada, centroId);
        var evaluador = new EvaluadorAptitudInbound(contratosContext, evidenciasContext, plantillasContext, tiposContext, alcanceDatos);
        // La portería no tiene cartera (su alcance de datos es ninguno): la acota el Centro asignado, ya comprobado antes.
        var evaluacion = await evaluador.EvaluarAsync(
            centroId, credencial.TrabajadorOrigenId, cancellationToken,
            completa ? AlcanceEvaluacionAptitud.CarteraDelActor : AlcanceEvaluacionAptitud.CentroAsignadoALaPorteria);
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
/// participación vigente de su Tenant TEC, o <paramref name="TokenCaducado"/>) y, con aptitud, la participación vigente que la
/// da. Con <paramref name="TokenCaducado"/> solo vale para la salida de DI-4, sobre la entrada abierta de esa misma credencial;
/// sin aptitud, su resultado es No autorizado y no hay participación que citar (la salida copia la de su entrada).
/// </summary>
internal sealed record CredencialComprobada(
    CredencialAcceso Credencial, DateOnly FechaMaxima, AptitudTrabajadorEvaluada? Aptitud, Guid? ParticipacionContratoAccesoId,
    bool TokenCaducado = false)
{
    public ResultadoComprobacionCredencial Resultado => Aptitud?.Dto.Estado switch
    {
        EstadoAptitudInbound.Apto => ResultadoComprobacionCredencial.Autorizado,
        EstadoAptitudInbound.EnTolerancia => ResultadoComprobacionCredencial.AutorizadoEnTolerancia,
        _ => ResultadoComprobacionCredencial.NoAutorizado,
    };
}
