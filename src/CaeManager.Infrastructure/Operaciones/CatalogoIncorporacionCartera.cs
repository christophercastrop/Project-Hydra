using CaeManager.Application.Common;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Configurations;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CaeManager.Infrastructure.Operaciones;

/// <inheritdoc cref="ICatalogoIncorporacionCartera" />
public class CatalogoIncorporacionCartera(
    CaeManagerDbContext dbContext,
    ICurrentUserService currentUserService)
    : ICatalogoIncorporacionCartera
{
    /// <summary>
    /// El rol que se guarda en la cartera de quien se incorpora. Fijo: la solicitud es de un
    /// Gestor CAE (contrato § 13). Desde la decisión Chris 2026-10-20 el rol guardado en la
    /// cartera ya no es el rol efectivo en el Tenant beneficiario —lo es el perfil de origen—:
    /// la cartera da acceso (al Gestor CAE) y alcance, no rol.
    /// </summary>
    private const string RolIncorporado = Roles.GestorCae;

    /// <summary>
    /// El rol que se guarda en la cartera que el relevo automático del principal emite al
    /// Coordinador CAE (ADR-011 § 2.7, enmienda 2026-10-08, puntos 2 y 3). Fijo, como
    /// <see cref="RolIncorporado"/>: ningún llamante elige el rol de una cartera emitida aquí.
    /// Una cartera externa solo guarda roles de Operación; el rol efectivo en el Tenant
    /// beneficiario es el perfil de origen de quien la recibe, con todos sus poderes, también
    /// los de Propiedad (decisión Chris 2026-10-20, que deroga «la Operación nunca concede
    /// roles de Propiedad»).
    /// </summary>
    private const string RolDeRelevo = Roles.CoordinadorCae;

    public async Task<IReadOnlyList<TenantCandidatoIncorporacion>> ObtenerCandidatosAsync(
        Guid operadorTenantId, Guid usuarioId, CancellationToken cancellationToken = default)
    {
        var asignables = await ObtenerAsignablesAsync(operadorTenantId, cancellationToken);
        if (asignables.Count == 0) return [];

        var propietarios = asignables.Select(o => o.PropietarioTenantId).ToList();
        var yaEnCartera = await PropietariosEnCarteraAsync(propietarios, operadorTenantId, usuarioId, cancellationToken);

        return asignables.Where(o => !yaEnCartera.Contains(o.PropietarioTenantId)).ToList();
    }

    public async Task<IReadOnlyList<TenantCandidatoIncorporacion>> ObtenerAsignablesAsync(
        Guid operadorTenantId, CancellationToken cancellationToken = default)
    {
        var operaciones = await (
            from operacion in OperacionesExternasVivas()
            join tenant in dbContext.Tenants on operacion.PropietarioTenantId equals tenant.Id
            where operacion.OperadorTenantId == operadorTenantId
            select new TenantCandidatoIncorporacion(operacion.PropietarioTenantId, tenant.Nombre, operacion.Id))
            .ToListAsync(cancellationToken);

        // Una sola entrada por Tenant propietario: si hubiera dos operaciones
        // universales vigentes (no debería, el índice de responsabilidad lo
        // impide), se pide sobre la más antigua de forma estable.
        return operaciones
            .GroupBy(o => o.PropietarioTenantId)
            .Select(g => g.OrderBy(o => o.AsignacionOperacionId).First())
            .OrderBy(o => o.Nombre)
            .ToList();
    }

    /// <summary>
    /// Las Asignaciones de Operación externas vivas: Outbound, del Tenant entero, no raíz,
    /// vigentes hoy, de un Operador CAE distinto del Tenant propietario y con su delegación de
    /// Operador CAE externo activa. Una sola definición para las dos miradas: la del Operador
    /// CAE (qué Tenants puede asignar) y la del Tenant propietario (quién lo gestiona).
    /// </summary>
    private IQueryable<AsignacionOperacion> OperacionesExternasVivas()
    {
        var ahora = DateTime.UtcNow;

        // Con la DelegacionTenant concreta de la que nació, no cualquiera del par
        // (AmparoDeOrigen): activa, sin caducar y sin revocaciones desde entonces.
        return from operacion in dbContext.AsignacionesOperacion
                   .AmparadasPorSuOrigen(dbContext.DelegacionesTenant, ahora)
                   .Where(OperacionDelServicioVigente(ahora))
               where !operacion.EsRaiz
                     && operacion.PropietarioTenantId != operacion.OperadorTenantId
                     && operacion.AmbitoRelacionClienteId == null
                     && operacion.AmbitoCentroId == null
                     && operacion.AmbitoTrabajadorId == null
                     && operacion.AmbitoProyectoId == null
               select operacion;
    }

    /// <summary>
    /// El servicio de todo lo que este catálogo lee, emite, retira o expira: Outbound (B-02a). La
    /// fila heredada de Operador Delegado autoriza el Tenant en Outbound por sí sola (vía heredada
    /// de <c>TenantsBeneficiariosAutorizados</c>), así que ninguna cartera ni operación de otro
    /// servicio puede emitirla, sostenerla, contar como cartera del Gestor CAE ni moverse desde la
    /// gestión de Outbound: cada consulta de abajo filtra por este valor o falla cerrado.
    /// </summary>
    internal const ServicioCae Servicio = TenantsBeneficiariosAutorizados.ServicioDelContexto;

    /// <summary>
    /// Qué es una Asignación de Operación de <see cref="Servicio"/> vigente en <paramref name="ahora"/>: en
    /// estado Vigente y dentro de su vigencia. Caducada por fecha (aún sin cerrar por el job), suspendida,
    /// programada o cerrada no lo es. Una sola definición para todo lo que este catálogo hace depender de que
    /// la operación siga autorizando (B-02a, sexta revisión de Codex): emitir una cartera, las operaciones
    /// externas vivas, sostener la fila heredada, filtrar las carteras vigentes y las carteras vivas con las
    /// que se autoriza (<see cref="CarterasQueAutorizanDelOperador"/>). Es el mismo criterio sobre la
    /// operación que <c>TenantsBeneficiariosAutorizados.CarterasPorOperacionDeLaOrganizacion</c> para
    /// dar acceso; las guardas sobre la cartera las pone cada mirada.
    /// </summary>
    private static System.Linq.Expressions.Expression<Func<AsignacionOperacion, bool>> OperacionDelServicioVigente(
        DateTime ahora) => o =>
        o.Servicio == Servicio
        && o.Estado == EstadoAsignacion.Vigente
        && o.VigenciaDesde <= ahora
        && (o.VigenciaHasta == null || ahora < o.VigenciaHasta);

    /// <summary>
    /// Las Asignaciones de Operación de <see cref="Servicio"/> que autorizan hoy: vigentes por estado y fechas
    /// (<see cref="OperacionDelServicioVigente"/>) y, si son externas, amparadas por la DelegacionTenant concreta de la
    /// que nacieron (<see cref="AmparoDeOrigen"/>). Es la única base de este catálogo para emitir una cartera o una fila
    /// heredada, sostener la fila heredada y decidir qué carteras autorizan (ronda 1 de Codex en la PR #2237): una
    /// operación que sobrevivió a la revocación o a la caducidad de su delegación sigue figurando Vigente, y por estado y
    /// fechas habría dejado aceptar una solicitud o una propuesta pendiente y emitir una fila heredada nueva.
    /// </summary>
    private static IQueryable<AsignacionOperacion> OperacionesQueAutorizan(CaeManagerDbContext dbContext, DateTime ahora) =>
        dbContext.AsignacionesOperacion
            .AmparadasPorSuOrigen(dbContext.DelegacionesTenant, ahora)
            .Where(OperacionDelServicioVigente(ahora));

    public Task<AsignacionOperacion?> ObtenerOperacionVigenteAsync(
        Guid asignacionOperacionId, CancellationToken cancellationToken = default) =>
        OperacionesQueAutorizan(dbContext, DateTime.UtcNow)
            .FirstOrDefaultAsync(o => o.Id == asignacionOperacionId, cancellationToken);

    public Task<ResultadoIncorporacionCartera> IncorporarAsync(
        SolicitudIncorporacionCartera solicitud, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(solicitud);

        return IncorporarAsync(
            solicitud.PropietarioTenantId, solicitud.OperadorTenantId, solicitud.AsignacionOperacionId,
            solicitud.SolicitanteUsuarioId, cancellationToken);
    }

    public async Task<ResultadoIncorporacionCartera> IncorporarAsync(
        Guid propietarioTenantId, Guid operadorTenantId, Guid asignacionOperacionId, Guid usuarioId,
        CancellationToken cancellationToken = default)
    {
        // Antes de leer nada que decida la emisión (ronda 2 de Codex en la PR #2253, alta 1).
        await BloquearVinculosDelParAsync(propietarioTenantId, operadorTenantId, cancellationToken);

        // La operación tiene que ser la externa de este Operador CAE sobre este
        // Tenant propietario, no solo existir y estar vigente: el Id viene de
        // quien llama, y colgar la cartera de otra operación daría el Tenant
        // propietario por una Asignación de Operación que no lo cubre.
        var operacion = await ObtenerOperacionVigenteAsync(asignacionOperacionId, cancellationToken);
        if (operacion is null
            || operacion.EsRaiz
            || operacion.PropietarioTenantId != propietarioTenantId
            || operacion.OperadorTenantId != operadorTenantId)
            return ResultadoIncorporacionCartera.Anulada(MotivoAnulacionSolicitudCartera.OperacionNoVigente);

        var ahora = DateTime.UtcNow;
        var vinculoId = await VinculoVivoConElOperadorAsync(
            propietarioTenantId, operadorTenantId, operacion.OrigenId, ahora, cancellationToken);
        if (vinculoId is null)
            return ResultadoIncorporacionCartera.Anulada(MotivoAnulacionSolicitudCartera.OperacionNoVigente);

        var yaEnCartera = await PropietariosEnCarteraAsync(
            [propietarioTenantId], operadorTenantId, usuarioId, cancellationToken);
        if (yaEnCartera.Count > 0)
            return ResultadoIncorporacionCartera.Anulada(MotivoAnulacionSolicitudCartera.YaEnCartera);

        var actorId = await currentUserService.ObtenerUsuarioActualIdAsync();

        var cartera = AsignacionCartera.Externa(
            operacion, usuarioId, RolIncorporado, AmbitoAsignacion.Universal,
            ahora, vigenciaHasta: null, ahora, actorId);

        // Regla de emisión de la marca de principal (ADR-011 § 2.7, enmienda 2026-10-08): la
        // cartera de Gestor CAE que entra en una operación sin principal vivo nace principal;
        // si ya lo hay, nace sin marca (cartera de apoyo). Vale para las tres vías que llegan
        // aquí —asignación directa, alta de Gestor CAE y solicitud aceptada—, todas decididas
        // por un Coordinador CAE o superior.
        if (!await PrincipalDeOperacion.HayPrincipalVivoAsync(dbContext, operacion, cancellationToken))
            cartera.DesignarPrincipal();

        dbContext.AsignacionesCartera.Add(cartera);

        // Doble escritura de F1: el selector de Tenant, el fan-out de Mi
        // trabajo y el rol dentro de un ámbito explícito enumeran todavía los
        // Tenants por la fila heredada, no por las carteras. Sin ella la
        // cartera existiría y el Gestor CAE no vería el Tenant en ningún sitio.
        // Con el contador sellado de la operación: el vínculo es su DelegacionTenant de origen, y el trigger de
        // inserción rechaza la fila si entre esta lectura y el guardado se revocó o se amplió (ronda 3 de Codex, alta 1).
        var filaHeredada = new AsignacionOperadorDelegado(
            vinculoId.Value, usuarioId, RolIncorporado, operacion.RevocacionesDelOrigen);
        dbContext.AsignacionesOperadorDelegadoConRevocadas.Add(filaHeredada);

        return new ResultadoIncorporacionCartera(cartera, filaHeredada.Id, null);
    }

    public async Task<ResultadoApoyoCartera> IncorporarApoyoAsync(
        PropuestaApoyoCartera propuesta, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(propuesta);

        // Antes de leer nada que decida la emisión, como en IncorporarAsync.
        await BloquearVinculosDelParAsync(propuesta.PropietarioTenantId, propuesta.OperadorTenantId, cancellationToken);

        var operacion = await ObtenerOperacionVigenteAsync(propuesta.AsignacionOperacionId, cancellationToken);
        if (operacion is null
            || operacion.EsRaiz
            || operacion.PropietarioTenantId != propuesta.PropietarioTenantId
            || operacion.OperadorTenantId != propuesta.OperadorTenantId)
            return ResultadoApoyoCartera.Anulada(MotivoAnulacionPropuestaApoyo.OperacionNoVigente);

        var ahora = DateTime.UtcNow;
        var vinculoId = await VinculoVivoConElOperadorAsync(
            propuesta.PropietarioTenantId, propuesta.OperadorTenantId, operacion.OrigenId, ahora, cancellationToken);
        if (vinculoId is null)
            return ResultadoApoyoCartera.Anulada(MotivoAnulacionPropuestaApoyo.OperacionNoVigente);

        // El apoyo lo propone el principal: si quien propuso ya no lleva la marca en una
        // cartera vigente de esta operación, la propuesta no se sostiene. Se lee seguida por
        // el contexto para poder escribirla abajo. La operación ya se exigió vigente arriba; la
        // lectura que autoriza es la misma de ObtenerCarterasVivasAsync.
        var principal = await CarterasQueAutorizanDelOperador(propuesta.OperadorTenantId)
            .FirstOrDefaultAsync(c => c.AsignacionOperacionId == propuesta.AsignacionOperacionId && c.EsPrincipal, cancellationToken);
        if (principal is null || principal.UsuarioId != propuesta.ProponenteUsuarioId)
            return ResultadoApoyoCartera.Anulada(MotivoAnulacionPropuestaApoyo.ProponenteYaNoEsPrincipal);

        var yaEnCartera = await PropietariosEnCarteraAsync(
            [propuesta.PropietarioTenantId], propuesta.OperadorTenantId, propuesta.DestinatarioUsuarioId, cancellationToken);
        if (yaEnCartera.Count > 0)
            return ResultadoApoyoCartera.Anulada(MotivoAnulacionPropuestaApoyo.YaEnCartera);

        // Fecha de fin opcional del apoyo: la que puso quien propuso. Si ya pasó, aceptar
        // emitiría una cartera que nace caducada; la propuesta ya no ofrece nada.
        if (propuesta.VigenciaHastaPropuesta is { } hasta && hasta <= ahora)
            return ResultadoApoyoCartera.Anulada(MotivoAnulacionPropuestaApoyo.FechaDeFinPasada);

        // Candado optimista sobre la marca: se renueva la versión de la cartera del principal
        // sin cambiarle nada más. Una designación, un relevo o un cierre que le quiten la marca
        // a la vez escriben esta misma fila, y uno de los dos guardados pierde por la versión.
        dbContext.Entry(principal).Property(c => c.Version).IsModified = true;

        var actorId = await currentUserService.ObtenerUsuarioActualIdAsync();

        // Cartera de apoyo: rol fijo Gestor CAE, Tenant entero, con la fecha de fin de la
        // propuesta si la lleva. Aquí no se marca principal nunca, haya o no principal vivo:
        // esa regla es de IncorporarAsync, que decide un Coordinador CAE o superior; un apoyo
        // lo origina un igual.
        var cartera = AsignacionCartera.Externa(
            operacion, propuesta.DestinatarioUsuarioId, RolIncorporado, AmbitoAsignacion.Universal,
            ahora, propuesta.VigenciaHastaPropuesta, ahora, actorId);
        dbContext.AsignacionesCartera.Add(cartera);

        // Misma doble escritura de F1 que IncorporarAsync.
        var filaHeredada = new AsignacionOperadorDelegado(
            vinculoId.Value, propuesta.DestinatarioUsuarioId, RolIncorporado, operacion.RevocacionesDelOrigen);
        dbContext.AsignacionesOperadorDelegadoConRevocadas.Add(filaHeredada);

        return new ResultadoApoyoCartera(cartera, filaHeredada.Id, null);
    }

    public async Task RetirarAsync(SolicitudIncorporacionCartera solicitud, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(solicitud);
        await ExigirOperacionDelServicioAsync(solicitud.AsignacionOperacionId, cancellationToken);
        var ahora = DateTime.UtcNow;

        if (solicitud.AsignacionCarteraId is { } carteraId)
        {
            var cartera = await dbContext.AsignacionesCartera
                .FirstOrDefaultAsync(c => c.Id == carteraId && c.Estado == EstadoAsignacion.Vigente, cancellationToken);
            cartera?.Cerrar(MotivoCierreAsignacion.RetiradaPorElOperador, ahora);
        }

        // La fila que creó la aceptación se borra por la misma regla que cualquier otro cierre
        // de cartera (B-02a, cuarta revisión de Codex): solo si al Gestor CAE no le queda otra
        // cartera que la sostenga. Antes se borraba siempre, y a quien le quedaba otra cartera
        // Outbound vigente del mismo Operador CAE externo sobre ese Tenant le desaparecía el
        // Tenant del selector. Solo esa fila: no las que ya tuviera por otro camino.
        if (solicitud.AsignacionOperadorDelegadoId is { } filaId)
        {
            IReadOnlyCollection<Guid> cerradas = solicitud.AsignacionCarteraId is { } cerrada ? [cerrada] : [];
            await RetirarFilaHeredadaSiSobraAsync(
                dbContext, solicitud.PropietarioTenantId, solicitud.OperadorTenantId, solicitud.SolicitanteUsuarioId,
                cerradas, ahora, cancellationToken, soloFilaId: filaId);
        }
    }

    /// <summary>
    /// Las Asignaciones de Cartera vivas de Gestor CAE y de Coordinador CAE de este Operador
    /// CAE: vigentes hoy, del Tenant entero, sobre una operación externa no raíz suya de
    /// <see cref="Servicio"/>, <b>esté como esté esa operación</b>. Es la mirada de gestión y de
    /// retirada de Asignaciones de Cartera: encender la marca, retirar la Asignación de Cartera de
    /// un Gestor CAE aunque su Asignación de Operación haya caducado o esté suspendida, listar y
    /// retirar los apoyos, salvo la marca de quien retira lo que concedió, que autoriza y sale de
    /// <see cref="CarterasQueAutorizanDelOperador"/>.
    /// Para revocar una incorporación mediante <c>RevocarIncorporacionCarteraCommand</c>, el
    /// Coordinador CAE necesita que la Asignación de Cartera vinculada siga vigente.
    /// Nada que <b>autorice</b> sale de aquí: eso es <see cref="CarterasQueAutorizanDelOperador"/>.
    /// Una cartera bajo una operación de otro servicio no es de este Operador CAE externo en Outbound.
    /// </summary>
    private IQueryable<AsignacionCartera> CarterasVivasDelOperador(Guid operadorTenantId) =>
        CarterasDelOperadorBajo(dbContext.AsignacionesOperacion, operadorTenantId);

    /// <summary>
    /// Las de <see cref="CarterasVivasDelOperador"/> cuya Asignación de Operación Outbound sigue
    /// vigente en estado y en fechas (<see cref="OperacionDelServicioVigente"/>): las únicas que
    /// autorizan algo (B-02a, sexta revisión de Codex). Es la lectura de
    /// <see cref="ObtenerCarterasVivasAsync"/>, con la que se decide quién es principal para proponer
    /// un apoyo o para retirar lo que concedió (<see cref="RetirarCarteraDeApoyoAsync"/>), a quién se designa principal y si un Gestor CAE o un Coordinador CAE supera la
    /// guarda de revocación de <c>EquipoDelOperadorCaeExterno</c>. Una cartera que sigue figurando
    /// vigente bajo una operación caducada o suspendida no da acceso por la vía de Operación, y no
    /// puede autorizar en su nombre; ante la duda, falla cerrada. A la cartera se le exige además
    /// que su vigencia haya empezado, como en la vía de acceso: una Vigente con inicio futuro no
    /// debería existir (nace Programada), y si existiera no autoriza.
    /// </summary>
    private IQueryable<AsignacionCartera> CarterasQueAutorizanDelOperador(Guid operadorTenantId)
    {
        var ahora = DateTime.UtcNow;

        // Bajo una operación que autoriza, amparo de origen incluido (ronda 1 de Codex en la PR #2237).
        return CarterasDelOperadorBajo(OperacionesQueAutorizan(dbContext, ahora), operadorTenantId)
            .Where(c => c.VigenciaDesde <= ahora);
    }

    private IQueryable<AsignacionCartera> CarterasDelOperadorBajo(
        IQueryable<AsignacionOperacion> operaciones, Guid operadorTenantId) =>
        from c in CarterasVivasDeTenantEntero()
        join o in operaciones on c.AsignacionOperacionId equals o.Id
        where !o.EsRaiz
              && o.Servicio == Servicio
              && o.OperadorTenantId == operadorTenantId
              && o.PropietarioTenantId == c.PropietarioTenantId
              && c.PropietarioTenantId != operadorTenantId
        select c;

    /// <summary>
    /// Qué es una cartera viva de Gestor CAE o de Coordinador CAE sobre el Tenant entero, sin
    /// decir de qué Operador CAE ni de qué Tenant propietario: eso lo acota cada mirada.
    /// </summary>
    private IQueryable<AsignacionCartera> CarterasVivasDeTenantEntero()
    {
        var ahora = DateTime.UtcNow;

        return dbContext.AsignacionesCartera.Where(CarteraDelTenantEntero).Where(c =>
            (c.Rol == RolIncorporado || c.Rol == RolDeRelevo)
            && c.Estado == EstadoAsignacion.Vigente
            && (c.VigenciaHasta == null || ahora < c.VigenciaHasta));
    }

    /// <summary>
    /// Cartera sin ninguna dimensión de ámbito: la del Tenant entero. Una sola definición para las
    /// carteras vivas y para la regla de la fila heredada, que no puede sostenerse en una cartera
    /// acotada (una dimensión reservada no concede nada).
    /// </summary>
    internal static readonly System.Linq.Expressions.Expression<Func<AsignacionCartera, bool>> CarteraDelTenantEntero = c =>
        c.AmbitoRelacionClienteId == null
        && c.AmbitoCentroId == null
        && c.AmbitoTrabajadorId == null
        && c.AmbitoProyectoId == null;

    /// <summary>
    /// Las Asignaciones de Cartera universales vigentes del usuario, con rol Gestor CAE, sobre
    /// una operación externa no raíz de este Operador CAE. Una sola definición para listar lo
    /// que se puede retirar y para retirarlo.
    /// </summary>
    private IQueryable<AsignacionCartera> CarterasUniversalesDelGestor(Guid operadorTenantId, Guid usuarioId) =>
        CarterasVivasDelOperador(operadorTenantId).Where(c => c.UsuarioId == usuarioId && c.Rol == RolIncorporado);

    public async Task<IReadOnlyList<CarteraVivaDeOperacion>> ObtenerCarterasVivasAsync(
        Guid operadorTenantId, Guid? propietarioTenantId, CancellationToken cancellationToken = default)
    {
        var vivas = await (
            from c in CarterasQueAutorizanDelOperador(operadorTenantId)
            join t in dbContext.Tenants on c.PropietarioTenantId equals t.Id
            where propietarioTenantId == null || c.PropietarioTenantId == propietarioTenantId
            select new CarteraVivaDeOperacion(
                c.AsignacionOperacionId, c.PropietarioTenantId, t.Nombre, c.UsuarioId, c.Rol!, c.EsPrincipal, c.VigenciaHasta))
            .ToListAsync(cancellationToken);

        return vivas
            .OrderBy(c => c.NombreTenant)
            .ThenBy(c => c.AsignacionOperacionId)
            .ThenByDescending(c => c.EsPrincipal)
            .ToList();
    }

    public async Task<IReadOnlyList<OperacionExternaSobreTenant>> ObtenerOperacionesExternasSobreTenantAsync(
        Guid propietarioTenantId, CancellationToken cancellationToken = default)
    {
        var operaciones = await (
            from operacion in OperacionesExternasVivas()
            join operador in dbContext.Tenants on operacion.OperadorTenantId equals operador.Id
            where operacion.PropietarioTenantId == propietarioTenantId
            select new { operacion.Id, operacion.OperadorTenantId, NombreOperador = operador.Nombre })
            .ToListAsync(cancellationToken);
        if (operaciones.Count == 0) return [];

        var operacionIds = operaciones.Select(o => o.Id).ToList();
        var carteras = await CarterasVivasDeTenantEntero()
            .Where(c => operacionIds.Contains(c.AsignacionOperacionId) && c.PropietarioTenantId == propietarioTenantId)
            .Select(c => new CarteraVivaDeOperacion(
                c.AsignacionOperacionId, c.PropietarioTenantId, string.Empty, c.UsuarioId, c.Rol!, c.EsPrincipal, c.VigenciaHasta))
            .ToListAsync(cancellationToken);
        var porOperacion = carteras.ToLookup(c => c.AsignacionOperacionId);

        return operaciones
            .OrderBy(o => o.NombreOperador)
            .ThenBy(o => o.Id)
            .Select(o => new OperacionExternaSobreTenant(
                o.Id, o.OperadorTenantId, o.NombreOperador,
                porOperacion[o.Id].OrderByDescending(c => c.EsPrincipal).ToList()))
            .ToList();
    }

    public async Task<IReadOnlyList<OperacionConPrincipal>> ObtenerOperacionesDondeEsPrincipalAsync(
        Guid operadorTenantId, Guid usuarioId, CancellationToken cancellationToken = default) =>
        await (
            from c in dbContext.AsignacionesCartera
            join o in dbContext.AsignacionesOperacion on c.AsignacionOperacionId equals o.Id
            where c.UsuarioId == usuarioId
                  && c.EsPrincipal
                  && c.Estado != EstadoAsignacion.Cerrada
                  && !o.EsRaiz
                  && o.Servicio == Servicio
                  && o.OperadorTenantId == operadorTenantId
                  && c.PropietarioTenantId != operadorTenantId
            select new OperacionConPrincipal(c.PropietarioTenantId, c.AsignacionOperacionId))
            .ToListAsync(cancellationToken);

    public async Task<bool> ApagarPrincipalAsync(
        Guid operadorTenantId, Guid asignacionOperacionId, Guid usuarioEsperadoId,
        CancellationToken cancellationToken = default)
    {
        var principal = await dbContext.AsignacionesCartera
            .FirstOrDefaultAsync(c => c.AsignacionOperacionId == asignacionOperacionId
                                      && c.OperadorTenantId == operadorTenantId
                                      && c.EsPrincipal
                                      && c.Estado != EstadoAsignacion.Cerrada
                                      && dbContext.AsignacionesOperacion.Any(o =>
                                          o.Id == c.AsignacionOperacionId && o.Servicio == Servicio), cancellationToken);
        if (principal is null || principal.UsuarioId != usuarioEsperadoId)
            return false;

        principal.DejarDeSerPrincipal();
        return true;
    }

    public async Task<bool> EncenderPrincipalAsync(
        Guid operadorTenantId, Guid asignacionOperacionId, Guid usuarioId,
        CancellationToken cancellationToken = default)
    {
        var operacion = await OperacionExternaDelOperadorAsync(asignacionOperacionId, operadorTenantId, cancellationToken);
        if (operacion is null || await PrincipalDeOperacion.HayPrincipalVivoAsync(dbContext, operacion, cancellationToken))
            return false;

        // Sin fecha de fin: un acceso temporal no lleva la marca (AsignacionCartera.DesignarPrincipal).
        var cartera = await CarterasVivasDelOperador(operadorTenantId)
            .FirstOrDefaultAsync(c => c.AsignacionOperacionId == asignacionOperacionId && c.UsuarioId == usuarioId
                                      && c.VigenciaHasta == null, cancellationToken);
        if (cartera is null)
            return false;

        cartera.DesignarPrincipal();
        return true;
    }

    public async Task<ResultadoRelevoPrincipal> RelevarPrincipalAsync(
        Guid propietarioTenantId, Guid operadorTenantId, Guid asignacionOperacionId, Guid coordinadorUsuarioId,
        CancellationToken cancellationToken = default)
    {
        var operacion = await OperacionExternaDelOperadorAsync(asignacionOperacionId, operadorTenantId, cancellationToken);
        if (operacion is null
            || operacion.PropietarioTenantId != propietarioTenantId
            || operacion.Estado == EstadoAsignacion.Cerrada
            || await PrincipalDeOperacion.HayPrincipalVivoAsync(dbContext, operacion, cancellationToken))
            return ResultadoRelevoPrincipal.SinRelevo;

        var ahora = DateTime.UtcNow;
        var suyas = await dbContext.AsignacionesCartera
            .Where(c => c.AsignacionOperacionId == asignacionOperacionId
                        && c.UsuarioId == coordinadorUsuarioId
                        && c.Estado != EstadoAsignacion.Cerrada)
            .ToListAsync(cancellationToken);

        var marcable = suyas.FirstOrDefault(c =>
            c.Estado == EstadoAsignacion.Vigente
            && c.VigenciaHasta == null
            && c.Ambito.EsUniversal
            && (c.Rol == RolIncorporado || c.Rol == RolDeRelevo));
        if (marcable is not null)
        {
            marcable.DesignarPrincipal();
            return ResultadoRelevoPrincipal.CarteraExistenteMarcada;
        }

        // Ya tiene otra cartera no cerrada bajo esta operación (de Consulta, suspendida, con fecha de fin): el
        // relevo no la sustituye ni le pone otra al lado. No se ensancha en silencio el alcance
        // que otro decidió; la operación queda sin principal.
        if (suyas.Count > 0)
            return ResultadoRelevoPrincipal.SinRelevo;

        // Emitir exige lo mismo que IncorporarAsync: operación vigente hoy y delegación viva, leídas con las
        // DelegacionesTenant del par ya bloqueadas. Lo de arriba no emite nada (marca o descarta), así que el
        // bloqueo se toma aquí, antes de la primera lectura que decide la emisión.
        await BloquearVinculosDelParAsync(propietarioTenantId, operadorTenantId, cancellationToken);
        if (await ObtenerOperacionVigenteAsync(asignacionOperacionId, cancellationToken) is not { } vigente)
            return ResultadoRelevoPrincipal.SinRelevo;

        var vinculoId = await VinculoVivoConElOperadorAsync(
            propietarioTenantId, operadorTenantId, vigente.OrigenId, ahora, cancellationToken);
        if (vinculoId is null)
            return ResultadoRelevoPrincipal.SinRelevo;

        // La fila heredada es única por delegación y usuario y su rol no cambia: si el
        // Coordinador CAE ya tiene una de Coordinador CAE se reutiliza; si la tiene de otro rol,
        // alguien decidió ese acceso y el relevo no lo cambia.
        var filaHeredada = await dbContext.AsignacionesOperadorDelegado
            .FirstOrDefaultAsync(a => a.DelegacionTenantId == vinculoId.Value && a.UsuarioId == coordinadorUsuarioId, cancellationToken);
        if (filaHeredada is not null && filaHeredada.Rol != RolDeRelevo)
            return ResultadoRelevoPrincipal.SinRelevo;

        var actorId = await currentUserService.ObtenerUsuarioActualIdAsync();
        var cartera = AsignacionCartera.Externa(
            operacion, coordinadorUsuarioId, RolDeRelevo, AmbitoAsignacion.Universal,
            ahora, vigenciaHasta: null, ahora, actorId);
        cartera.DesignarPrincipal();
        dbContext.AsignacionesCartera.Add(cartera);

        // Misma doble escritura de F1 que IncorporarAsync: sin la fila heredada el Coordinador
        // CAE tendría la cartera y no vería el Tenant en el selector.
        if (filaHeredada is null)
            dbContext.AsignacionesOperadorDelegadoConRevocadas.Add(
                new AsignacionOperadorDelegado(
                    vinculoId.Value, coordinadorUsuarioId, RolDeRelevo, operacion.RevocacionesDelOrigen));

        return ResultadoRelevoPrincipal.CarteraEmitida;
    }

    /// <summary>
    /// La delegación viva de Operador CAE externo de ese Tenant propietario hacia ese Operador CAE
    /// de la que cuelga la fila heredada de la doble escritura: la DelegacionTenant de origen de la operación
    /// (<paramref name="origenId"/>), no cualquiera viva del par. Una fila heredada colgada de otra delegación del
    /// par sobreviviría a la revocación de la que de verdad ampara la operación (ronda 1 de Codex en la PR #2237).
    /// Sin origen no hay vínculo: falla cerrada.
    /// </summary>
    private Task<Guid?> VinculoVivoConElOperadorAsync(
        Guid propietarioTenantId, Guid operadorTenantId, Guid? origenId, DateTime ahora, CancellationToken cancellationToken) =>
        dbContext.DelegacionesTenant
            .Where(d => d.Id == origenId
                        && d.TenantClienteId == propietarioTenantId
                        && d.TenantConsultoraId == operadorTenantId
                        && d.Proposito == PropositoDelegacion.OperadorExterno
                        && d.Activa
                        && (d.ExpiraEnUtc == null || d.ExpiraEnUtc > ahora))
            .OrderBy(d => d.CreadoEnUtc)
            .Select(d => (Guid?)d.Id)
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>
    /// Bloquea con <c>FOR SHARE</c>, hasta el final de la transacción, todas las DelegacionesTenant de Operador CAE
    /// externo del par, activas o no, en orden de Id (ronda 2 de Codex en la PR #2253, alta 1). Se llama antes de la
    /// primera lectura que decide emitir una cartera y su fila heredada: con la base en READ COMMITTED, cada lectura
    /// posterior ve lo último confirmado, y ninguna revocación, reactivación ni ampliación de caducidad del par se
    /// confirma entre esas lecturas y el guardado. Si hay una en vuelo, se espera a ella y se decide sobre lo que
    /// confirmó: la operación que dejó sin amparo no emite nada, en vez de colgar una fila heredada nueva de una
    /// delegación revocada que volvería a autorizar al reactivarse. Sin la condición de activa en el bloqueo, por el
    /// mismo motivo que en <c>asignacion_operacion_sella_origen</c>: una candidata revocada mientras se espera no sale
    /// del bloqueo en silencio.
    ///
    /// <para>
    /// En el alta, la solicitud aceptada y la propuesta de apoyo, el orden es el de la revocación por Soporte TALVEG
    /// (migración <c>SoporteRevocaOperacionesOutboundAcotadas</c>): primero la DelegacionTenant y después la operación y
    /// sus carteras. En el relevo del principal no: la transacción ya guardó el cierre o el apagado de una cartera antes
    /// de llegar aquí, y frente a una revocación concurrente, de Soporte o de <c>DesactivarDelegacionTenantCommand</c>, puede
    /// acabar en interbloqueo (40P01), que PostgreSQL resuelve abortando una de las dos; falla cerrado. La revocación por
    /// <c>DesactivarDelegacionTenantCommand</c> sigue el mismo orden que la de Soporte: bloquea la delegación con
    /// <c>FOR UPDATE</c> antes de leer la operación y las carteras que cierra, así que este bloqueo también la ordena (ronda 3
    /// de la PR #2253). Bajo la RLS de quien escribe,
    /// como el trigger: las lecturas que deciden se hacen con la misma visibilidad, y
    /// una delegación invisible tampoco ampara nada.
    /// </para>
    ///
    /// <para>
    /// Solo dentro de una transacción: fuera de ella el bloqueo se soltaría en la misma sentencia. Las seis entradas de
    /// producción que emiten por aquí abren la suya con <c>ITransaccionDeComando</c> (alta de Gestor CAE, asignación de
    /// cartera, solicitud aceptada, propuesta de apoyo aceptada, relevo y asunción del principal). Sin transacción, o
    /// fuera de PostgreSQL, no bloquea: es el caso de las pruebas que llaman al catálogo directamente.
    /// </para>
    /// </summary>
    private async Task BloquearVinculosDelParAsync(
        Guid propietarioTenantId, Guid operadorTenantId, CancellationToken cancellationToken)
    {
        if (!dbContext.Database.IsRelational() || dbContext.Database.CurrentTransaction is null)
            return;

        await RetenerAsync(dbContext, propietarioTenantId, operadorTenantId, Bloqueo.Vinculos, cancellationToken);
    }

    internal static async Task BloquearCoberturaInboundAsync(CaeManagerDbContext db, Guid propietario, CancellationToken ct)
    {
        // El FOR UPDATE de la operación espera también el FOR KEY SHARE de la FK de una primera cartera.
        // En otra sentencia se ven las carteras que se confirmaron durante esa espera.
        await RetenerAsync(db, propietario, Guid.Empty, Bloqueo.Operaciones, ct);
        await RetenerAsync(db, propietario, Guid.Empty, Bloqueo.Carteras, ct);
    }

    private enum Bloqueo { Vinculos, Operaciones, Carteras }

    private static async Task RetenerAsync(CaeManagerDbContext dbContext, Guid propietarioTenantId,
        Guid operadorTenantId, Bloqueo bloqueo, CancellationToken cancellationToken)
    {
        await dbContext.Database.SqlQuery<Guid>(bloqueo switch
        {
            Bloqueo.Vinculos => $"""
                SELECT "Id" AS "Value" FROM "DelegacionesTenant"
                WHERE "TenantClienteId" = {propietarioTenantId}
                  AND "TenantConsultoraId" = {operadorTenantId}
                  AND "Proposito" = 'OperadorExterno'
                ORDER BY "Id" FOR SHARE
                """,
            Bloqueo.Operaciones => $"""
                SELECT "Id" AS "Value" FROM "AsignacionesOperacion"
                WHERE "PropietarioTenantId" = {propietarioTenantId} AND "Servicio" = 'Inbound'
                ORDER BY "Id" FOR UPDATE
                """,
            Bloqueo.Carteras => $"""
                SELECT c."Id" AS "Value" FROM "AsignacionesCartera" c
                JOIN "AsignacionesOperacion" o ON o."Id" = c."AsignacionOperacionId" AND o."PropietarioTenantId" = c."PropietarioTenantId"
                WHERE c."PropietarioTenantId" = {propietarioTenantId} AND o."Servicio" = 'Inbound'
                ORDER BY c."Id" FOR SHARE OF c
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(bloqueo))
        }).ToListAsync(cancellationToken);
    }

    /// <summary>
    /// La operación externa, no raíz, de <see cref="Servicio"/>, de este Operador CAE; <c>null</c>
    /// si el Id es de otra. Sobre una operación de otro servicio ni se enciende la marca ni se
    /// releva al principal: el relevo emitiría una fila heredada que abre Outbound.
    /// </summary>
    private Task<AsignacionOperacion?> OperacionExternaDelOperadorAsync(
        Guid asignacionOperacionId, Guid operadorTenantId, CancellationToken cancellationToken) =>
        dbContext.AsignacionesOperacion.FirstOrDefaultAsync(
            o => o.Id == asignacionOperacionId
                 && o.Servicio == Servicio
                 && !o.EsRaiz
                 && o.OperadorTenantId == operadorTenantId
                 && o.PropietarioTenantId != operadorTenantId, cancellationToken);

    public async Task<IReadOnlyList<TenantEnCarteraDeGestor>> ObtenerCarteraUniversalAsync(
        Guid operadorTenantId, Guid usuarioId, CancellationToken cancellationToken = default)
    {
        var enCartera = await (
            from c in CarterasUniversalesDelGestor(operadorTenantId, usuarioId)
            join t in dbContext.Tenants on c.PropietarioTenantId equals t.Id
            select new TenantEnCarteraDeGestor(c.PropietarioTenantId, t.Nombre))
            .ToListAsync(cancellationToken);

        return enCartera
            .GroupBy(t => t.PropietarioTenantId)
            .Select(g => g.First())
            .OrderBy(t => t.Nombre)
            .ToList();
    }

    public async Task<bool> RetirarCarteraUniversalAsync(
        Guid propietarioTenantId, Guid operadorTenantId, Guid usuarioId, Guid actorUsuarioId,
        CancellationToken cancellationToken = default)
    {
        var carteras = await CarterasUniversalesDelGestor(operadorTenantId, usuarioId)
            .Where(c => c.PropietarioTenantId == propietarioTenantId)
            .ToListAsync(cancellationToken);
        if (carteras.Count == 0) return false;

        await CerrarPorRetiradaAsync(carteras, propietarioTenantId, operadorTenantId, usuarioId, actorUsuarioId, cancellationToken);
        return true;
    }

    public async Task<IReadOnlyList<ApoyoVivoDeCartera>> ObtenerApoyosVivosAsync(
        Guid operadorTenantId, CancellationToken cancellationToken = default)
    {
        var apoyos = await (
            from p in dbContext.PropuestasApoyoCartera
            join c in CarterasVivasDelOperador(operadorTenantId) on p.AsignacionCarteraId equals (Guid?)c.Id
            join t in dbContext.Tenants on c.PropietarioTenantId equals t.Id
            where p.OperadorTenantId == operadorTenantId
                  && p.Estado == EstadoPropuestaApoyoCartera.Aceptada
                  && c.UsuarioId == p.DestinatarioUsuarioId
                  && c.Rol == RolIncorporado
                  && !c.EsPrincipal
            select new ApoyoVivoDeCartera(
                p.Id, c.AsignacionOperacionId, c.PropietarioTenantId, t.Nombre,
                p.DestinatarioUsuarioId, p.ProponenteUsuarioId, c.VigenciaHasta))
            .ToListAsync(cancellationToken);

        return apoyos.OrderBy(a => a.NombreTenant).ThenBy(a => a.PropuestaId).ToList();
    }

    /// <summary>
    /// Falla cerrado (B-02a) antes de que una retirada por Id toque una cartera o una fila
    /// heredada de una Asignación de Operación de otro servicio. Hoy no se llega aquí: las
    /// solicitudes y las propuestas solo nacen sobre operaciones Outbound
    /// (<see cref="ObtenerOperacionVigenteAsync"/>). Si un escritor de otro servicio las
    /// reutilizase, cerrar su cartera retiraría el acceso a Outbound de quien solo se sostiene
    /// por ella. La retirada corre en la posición del Tenant propietario, donde la operación
    /// es visible.
    /// </summary>
    private async Task ExigirOperacionDelServicioAsync(Guid asignacionOperacionId, CancellationToken cancellationToken)
    {
        if (!await dbContext.AsignacionesOperacion
                .AnyAsync(o => o.Id == asignacionOperacionId && o.Servicio == Servicio, cancellationToken))
            throw new InvalidOperationException(
                $"La Asignación de Operación {asignacionOperacionId} no es de {Servicio}: no se retira desde el contexto de {Servicio}.");
    }

    public async Task<ResultadoRetiradaApoyo> RetirarCarteraDeApoyoAsync(
        PropuestaApoyoCartera propuesta, Guid actorUsuarioId, bool exigirProponentePrincipal,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(propuesta);
        if (propuesta.Estado != EstadoPropuestaApoyoCartera.Aceptada || propuesta.AsignacionCarteraId is not { } carteraId)
            throw new InvalidOperationException("Solo se retira el apoyo de una propuesta aceptada.");

        // Antes de cualquier transición de la propuesta o de la cartera (medio previo de la PR #2215): dar por
        // terminada la propuesta de una cartera que ya estaba cerrada también es una escritura, y con la comprobación
        // detrás la de una operación de otro servicio se terminaba sin fallar.
        await ExigirOperacionDelServicioAsync(propuesta.AsignacionOperacionId, cancellationToken);

        // Seguida por el contexto: su versión es la que detecta que alguien le puso la marca
        // de principal, o la cerró, entre esta lectura y el guardado.
        var cartera = await dbContext.AsignacionesCartera.FirstOrDefaultAsync(
            c => c.Id == carteraId
                 && c.OperadorTenantId == propuesta.OperadorTenantId
                 && c.PropietarioTenantId == propuesta.PropietarioTenantId
                 && c.UsuarioId == propuesta.DestinatarioUsuarioId, cancellationToken);

        // IncorporarApoyoAsync la emite bajo la operación de la propuesta; si colgase de otra, se exige también esa
        // antes de tocar nada.
        if (cartera is not null && cartera.AsignacionOperacionId != propuesta.AsignacionOperacionId)
            await ExigirOperacionDelServicioAsync(cartera.AsignacionOperacionId, cancellationToken);

        // Cerrada (caducó, cayó con la operación, otro la retiró): ya no hay apoyo que retirar.
        // Solo queda poner la propuesta al día.
        if (cartera is null || cartera.Estado == EstadoAsignacion.Cerrada)
        {
            propuesta.Terminar();
            return ResultadoRetiradaApoyo.YaEstabaCerrada;
        }

        if (cartera.EsPrincipal)
            return ResultadoRetiradaApoyo.YaNoEsDeApoyo;

        if (exigirProponentePrincipal)
        {
            // La autoridad de quien concedió el apoyo es su marca en una cartera que autoriza: operación Outbound vigente
            // en estado y en fechas y amparada por su origen, como al proponerlo (IncorporarApoyoAsync) y como en la
            // lista que le ofrece retirarlo (ObtenerCarterasVivasAsync). Con la mirada base, el principal de una
            // operación caducada, suspendida, programada o cerrada retiraba lo concedido (medio previo de la PR #2215);
            // ahora falla cerrado. Desasignarse y revocar siguen en la mirada base: quitar lo que ya no autoriza no se
            // bloquea.
            var principal = await CarterasQueAutorizanDelOperador(propuesta.OperadorTenantId)
                .FirstOrDefaultAsync(c => c.AsignacionOperacionId == propuesta.AsignacionOperacionId && c.EsPrincipal, cancellationToken);
            if (principal is null || principal.UsuarioId != propuesta.ProponenteUsuarioId)
                return ResultadoRetiradaApoyo.ProponenteYaNoEsPrincipal;

            // Mismo candado optimista que IncorporarApoyoAsync: si la marca cambia de manos a
            // la vez, uno de los dos guardados pierde por la versión de esta fila.
            dbContext.Entry(principal).Property(c => c.Version).IsModified = true;
        }

        await CerrarPorRetiradaAsync(
            [cartera], propuesta.PropietarioTenantId, propuesta.OperadorTenantId, propuesta.DestinatarioUsuarioId,
            actorUsuarioId, cancellationToken);
        return ResultadoRetiradaApoyo.Retirada;
    }

    /// <summary>
    /// El camino único de la retirada de una cartera del Tenant entero: cierra las carteras
    /// dadas, pone al día la solicitud de incorporación o la propuesta de apoyo que las creó y
    /// borra la fila heredada de Operador Delegado si ya no la sostiene ninguna otra cartera.
    /// </summary>
    private async Task CerrarPorRetiradaAsync(
        IReadOnlyCollection<AsignacionCartera> carteras, Guid propietarioTenantId, Guid operadorTenantId,
        Guid usuarioId, Guid actorUsuarioId, CancellationToken cancellationToken)
    {
        var ahora = DateTime.UtcNow;
        foreach (var cartera in carteras)
            cartera.Cerrar(MotivoCierreAsignacion.RetiradaPorElOperador, ahora);
        var cerradas = carteras.Select(c => c.Id).ToList();

        // La solicitud que creó esa cartera deja de estar «aceptada» con una cartera cerrada.
        var solicitudes = await dbContext.SolicitudesIncorporacionCartera
            .Where(s => s.OperadorTenantId == operadorTenantId
                        && s.SolicitanteUsuarioId == usuarioId
                        && s.Estado == EstadoSolicitudIncorporacionCartera.Aceptada
                        && s.AsignacionCarteraId != null && cerradas.Contains(s.AsignacionCarteraId.Value))
            .ToListAsync(cancellationToken);
        foreach (var solicitud in solicitudes)
            solicitud.Revocar(actorUsuarioId, ahora);

        // Y la propuesta de apoyo que la emitió, igual: el apoyo terminó.
        var propuestas = await dbContext.PropuestasApoyoCartera
            .Where(p => p.OperadorTenantId == operadorTenantId
                        && p.DestinatarioUsuarioId == usuarioId
                        && p.Estado == EstadoPropuestaApoyoCartera.Aceptada
                        && p.AsignacionCarteraId != null && cerradas.Contains(p.AsignacionCarteraId.Value))
            .ToListAsync(cancellationToken);
        foreach (var propuesta in propuestas)
            propuesta.Terminar();

        await RetirarFilaHeredadaSiSobraAsync(
            dbContext, propietarioTenantId, operadorTenantId, usuarioId, cerradas, ahora, cancellationToken);
    }

    /// <summary>
    /// Borra la fila heredada de Operador Delegado del usuario sobre ese Tenant propietario
    /// <b>solo si no le queda otra cartera vigente</b> en él (de otro rol, o bajo otra
    /// operación) <b>de <see cref="Servicio"/> y de este mismo Operador CAE externo</b>: esa otra
    /// sigue necesitando que el Tenant le aparezca. Una cartera bajo una operación de otro servicio
    /// no la sostiene: la fila abre Outbound, y mantenerla viva por una cartera Inbound abriría
    /// Outbound sin cartera de Outbound que lo ampare. Tampoco una bajo una operación de otro
    /// Operador CAE, externo o interno (B-02a, tercera revisión de Codex): la fila cuelga de la
    /// delegación hacia el Operador CAE externo <paramref name="operadorTenantId"/>, y una cartera
    /// de otro Operador CAE para este usuario
    /// es un estado inválido (el usuario pertenece al Tenant del Operador CAE de su cartera,
    /// <see cref="AsignacionCartera.UsuarioId"/>); ante él se falla cerrado y la fila se retira.
    /// Se mira el Operador CAE de la Asignación de Operación, que es de donde la cartera lo
    /// copia. La fila heredada
    /// autoriza el Tenant por sí sola (vía heredada de <c>TenantsBeneficiariosAutorizados</c>),
    /// así que <b>todo cierre de una cartera externa del Tenant entero tiene que pasar por
    /// aquí</b>: sin ello la cartera quedaría cerrada y el acceso, intacto. Lo usan la retirada
    /// (también la de una solicitud aceptada que se revoca, <see cref="RetirarAsync"/>) y el
    /// cierre por caducidad, por la fecha de la cartera o en cascada por la de su operación
    /// (<see cref="ExpiracionAsignacionesHostedService"/>). Con <paramref name="soloFilaId"/> se
    /// borra solo esa fila, si es de esta delegación; sin él, todas las del usuario en ella.
    /// Sin guardar.
    ///
    /// <para>
    /// La otra cartera solo sostiene la fila si <b>ella y su Asignación de Operación están
    /// vigentes</b> (B-02a, cuarta revisión de Codex): la cartera, en estado Vigente, del Tenant
    /// entero y dentro de su vigencia; su operación, externa y no raíz sobre este Tenant
    /// propietario, en estado Vigente y dentro de su vigencia. Una cartera que sigue figurando
    /// vigente bajo una operación caducada, suspendida, programada o cerrada no da acceso por la
    /// vía de Operación (<c>TenantsBeneficiariosAutorizados.CarterasPorOperacionDeLaOrganizacion</c>
    /// exige lo mismo), y si sostuviera la fila, la vía heredada lo seguiría dando. Ante la duda
    /// se falla cerrado: una operación suspendida no conserva la fila para cuando se reanude.
    /// </para>
    /// </summary>
    internal static async Task RetirarFilaHeredadaSiSobraAsync(
        CaeManagerDbContext dbContext, Guid propietarioTenantId, Guid operadorTenantId, Guid usuarioId,
        IReadOnlyCollection<Guid> carterasCerradas, DateTime ahora, CancellationToken cancellationToken,
        Guid? soloFilaId = null)
    {
        // Solo la cartera bajo una operación que autoriza, amparo de origen incluido, sostiene la fila heredada: la de
        // una operación sin origen o que sobrevivió a una revocación no (ronda 1 de Codex en las PR #2253 y #2237).
        // Escrito en línea (es OperacionesQueAutorizan) para que la fuente del join sea la tabla con su filtro de
        // Servicio a la vista del trinquete de acceso crudo (ADR-013 § 4.6).
        var leQuedaOtra = await (
            from c in dbContext.AsignacionesCartera.Where(CarteraDelTenantEntero)
            join o in dbContext.AsignacionesOperacion
                    .AmparadasPorSuOrigen(dbContext.DelegacionesTenant, ahora)
                    .Where(OperacionDelServicioVigente(ahora))
                on c.AsignacionOperacionId equals o.Id
            where c.UsuarioId == usuarioId
                  && c.PropietarioTenantId == propietarioTenantId
                  && !carterasCerradas.Contains(c.Id)
                  && c.Estado == EstadoAsignacion.Vigente
                  && c.VigenciaDesde <= ahora
                  && (c.VigenciaHasta == null || ahora < c.VigenciaHasta)
                  && o.Servicio == Servicio
                  && o.OperadorTenantId == operadorTenantId
                  && o.PropietarioTenantId == propietarioTenantId
                  && o.PropietarioTenantId != operadorTenantId
                  && !o.EsRaiz
            select c.Id)
            .AnyAsync(cancellationToken);
        if (leQuedaOtra)
            return;

        var filas = await (
            from fila in dbContext.AsignacionesOperadorDelegado
            join vinculo in dbContext.DelegacionesTenant on fila.DelegacionTenantId equals vinculo.Id
            where fila.UsuarioId == usuarioId
                  && (soloFilaId == null || fila.Id == soloFilaId)
                  && vinculo.TenantClienteId == propietarioTenantId
                  && vinculo.TenantConsultoraId == operadorTenantId
                  && vinculo.Proposito == PropositoDelegacion.OperadorExterno
            select fila)
            .ToListAsync(cancellationToken);
        dbContext.AsignacionesOperadorDelegadoConRevocadas.RemoveRange(filas);
    }

    /// <summary>Las restricciones únicas cuya violación es la carrera esperada, no un defecto.</summary>
    private static readonly HashSet<string> RestriccionesDeCarrera =
    [
        SolicitudIncorporacionCarteraConfiguration.IndicePendienteUnica,
        // Dos propuestas de apoyo a la vez al mismo destinatario sobre la misma operación.
        PropuestaApoyoCarteraConfiguration.IndicePendienteUnica,
        "IX_AsignacionesCartera_UsuarioUniversalVigente",
        // Dos emisiones simultáneas a Gestores CAE distintos sobre una operación sin principal:
        // las dos nacen marcadas y el índice deja pasar una. La que pierde se reintenta y nace
        // sin marca. También lo pierden una designación de principal o un relevo que llegan
        // cuando otro ya puso la marca: fallan enteros, dentro de su transacción.
        AsignacionCarteraConfiguration.IndicePrincipalPorOperacion,
        "IX_AsignacionesOperadorDelegado_DelegacionTenantId_UsuarioId",
    ];

    public async Task<bool> GuardarDetectandoCarreraAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            dbContext.ChangeTracker.Clear();
            return false;
        }
        // Mismo patrón que OperacionImportacionRepository: se comprueba el
        // nombre de la restricción, no cualquier 23505.
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: "23505" } pg
                                           && pg.ConstraintName is { } restriccion
                                           && RestriccionesDeCarrera.Contains(restriccion))
        {
            // Un SaveChanges fallido no revierte el estado Added en memoria: sin
            // el Clear, lo que perdió la carrera se colaría en el siguiente
            // SaveChanges del mismo contexto.
            dbContext.ChangeTracker.Clear();
            return false;
        }
    }

    public void DescartarPendientes() => dbContext.ChangeTracker.Clear();

    public async Task<IReadOnlySet<Guid>> FiltrarCarterasVigentesAsync(
        IReadOnlyCollection<Guid> asignacionCarteraIds, CancellationToken cancellationToken = default)
    {
        if (asignacionCarteraIds.Count == 0) return new HashSet<Guid>();

        // La cartera y la Asignación de Operación que la sostiene, las dos vigentes (mismo
        // criterio que ObtenerOperacionVigenteAsync): una operación caducada o suspendida deja
        // la cartera sin efecto aunque la propia cartera siga marcada como vigente. Y la operación
        // amparada por su origen, como en los demás lectores de este catálogo (Codex r2 en la
        // PR #2237, media 9): una DelegacionTenant revocada deja sin efecto la cartera.
        var ahora = DateTime.UtcNow;
        var vigentes = await (
                from c in dbContext.AsignacionesCartera
                join o in dbContext.AsignacionesOperacion
                    .AmparadasPorSuOrigen(dbContext.DelegacionesTenant, ahora)
                    .Where(OperacionDelServicioVigente(ahora)) on c.AsignacionOperacionId equals o.Id
                where asignacionCarteraIds.Contains(c.Id)
                      && c.Estado == EstadoAsignacion.Vigente
                      && (c.VigenciaHasta == null || ahora < c.VigenciaHasta)
                select c.Id)
            .ToListAsync(cancellationToken);

        return vigentes.ToHashSet();
    }

    /// <summary>
    /// De <paramref name="propietarios"/>, los que el usuario ya tiene en su
    /// cartera — ver «En su cartera» en <see cref="ICatalogoIncorporacionCartera"/>. Solo cuenta
    /// una cartera bajo una operación de <see cref="Servicio"/>: una de otro servicio no deja al
    /// Tenant propietario «ya en cartera» en Outbound.
    /// </summary>
    private async Task<HashSet<Guid>> PropietariosEnCarteraAsync(
        IReadOnlyCollection<Guid> propietarios, Guid operadorTenantId, Guid usuarioId, CancellationToken cancellationToken)
    {
        var ahora = DateTime.UtcNow;

        var porCartera = await dbContext.AsignacionesCartera
            .Where(c => c.UsuarioId == usuarioId
                        && propietarios.Contains(c.PropietarioTenantId)
                        && c.Estado == EstadoAsignacion.Vigente
                        && (c.VigenciaHasta == null || ahora < c.VigenciaHasta)
                        && dbContext.AsignacionesOperacion.Any(o => o.Id == c.AsignacionOperacionId && o.Servicio == Servicio))
            .Select(c => c.PropietarioTenantId)
            .ToListAsync(cancellationToken);

        var porFilaHeredada = await (
            from asignacion in dbContext.AsignacionesOperadorDelegado
            join vinculo in dbContext.DelegacionesTenant on asignacion.DelegacionTenantId equals vinculo.Id
            where asignacion.UsuarioId == usuarioId
                  && propietarios.Contains(vinculo.TenantClienteId)
                  && vinculo.TenantConsultoraId == operadorTenantId
                  && vinculo.Activa
                  && (vinculo.ExpiraEnUtc == null || vinculo.ExpiraEnUtc > ahora)
            select vinculo.TenantClienteId)
            .ToListAsync(cancellationToken);

        return porCartera.Concat(porFilaHeredada).ToHashSet();
    }
}
