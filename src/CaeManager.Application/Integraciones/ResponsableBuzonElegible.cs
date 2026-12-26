using CaeManager.Application.Clientes;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Tenants;
using CaeManager.Application.Usuarios;
using CaeManager.Domain.Integraciones;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Integraciones;

/// <summary>Por qué una cuenta no puede atender las conversaciones de un buzón.</summary>
public enum MotivoResponsableNoElegible
{
    NoAlcanzable,
    Desactivado,
    RolSinGestion,
    SinCarteraSobreLaEmpresa,

    /// <summary>Solo al preguntar por una conversación sin Cliente empresarial: la cuenta no ve la cola de triaje.</summary>
    SinAccesoATriaje,
}

/// <summary>
/// ¿Puede esta cuenta atender lo que entra por este buzón? La misma regla al fijar el responsable y al ingerir
/// cada conversación nueva, porque rol, cuenta y cartera cambian después de fijarlo. Se pregunta por un tercero,
/// sin sesión: en la ingesta no hay usuario, solo el Tenant propietario del buzón como Tenant activo. Vale también para
/// una línea de WhatsApp, que pregunta por el Cliente empresarial de cada conversación
/// (<see cref="EvaluarParaClienteEmpresarialAsync"/>).
///
/// <para>
/// Las cuentas se leen bajo RLS. Quien no se ve desde el Tenant activo es <see cref="MotivoResponsableNoElegible.NoAlcanzable"/>,
/// y sin Tenant activo no se ve ninguna: quien llama tiene que haber leído ya la conexión en ese mismo contexto, que sin
/// Tenant activo tampoco se vería. Una lectura que falla lanza; nunca se responde como que nadie puede atender.
/// </para>
///
/// <list type="number">
/// <item>alcanzable desde el Tenant activo (propia o Operador CAE externo delegado vigente);</item>
/// <item>activa;</item>
/// <item>con un rol de gestión que escribe: ni el rol Cliente de portal ni Consulta responden un correo;</item>
/// <item>con acceso al Cliente empresarial del buzón: Administrador y Dirección CAE lo tienen por su rol, sin más
/// condición; Gestor CAE por su Asignación de Cartera; Coordinador CAE por la suya, la de su equipo o, si entra por
/// la vía de Operación, por el Tenant entero. Quien alcanza por el Tenant entero solo alcanza las Empresas que son
/// Cliente empresarial (<c>EsCritico</c> informado), como <c>AlcanceDatosService.ObtenerClienteIdsVisiblesAsync</c>;
/// bajo una operación acotada, solo la de esa operación. Un buzón sin Cliente empresarial no pide cartera
/// (<see cref="AlcanceDatosServiceExtensions.ClienteOpcionalVisibleAsync"/>) y ahí decide solo el rol; pero las
/// conversaciones sin ancla que entran por él van a la cola de triaje, que solo ve quien pasa
/// <see cref="IAlcanceDatosService.TriajeVisibleAsync"/> (D-6 b, R-3a). Al preguntar por la conversación y no por el
/// buzón (<see cref="EvaluarParaClienteEmpresarialAsync"/>), esa misma condición decide también quién la atiende.</item>
/// </list>
///
/// <para>
/// El acceso al buzón no necesita otra comprobación: uno compartido lo ve la gestión del Tenant, y el de un buzón
/// personal solo lo tiene su propietario, que es siempre su responsable efectivo.
/// </para>
///
/// <para>
/// <b>Solo deniega el enrutado, no restringe datos ni concede nada.</b> Quién ve qué lo sigue decidiendo
/// <c>AlcanceDatosService</c>; esto repite su ámbito efectivo desde la posición de propietario para no dejar una
/// conversación en manos de quien no la vería.
/// </para>
///
/// <para>
/// <b>Una cuenta de un Operador CAE externo se evalúa por la vía con la que entraría</b>
/// (<c>CurrentUserService.ResolverRolParaAmbitoExplicitoAsync</c>), no por el rol guardado en su Asignación de Operador
/// Delegado: por la vía de Operación rige su perfil de origen; el rol guardado solo rige por la vía heredada. Si el
/// perfil no se puede determinar, o es Soporte TALVEG, no atiende (<see cref="DestinoCartera.PerfilDeOrigen"/>). Es el
/// perfil de la cuenta: sin sesión no se conoce una restricción de login local, y ese usuario puede recibir una
/// conversación que en esa sesión solo lea.
/// </para>
/// </summary>
public class ResponsableBuzonElegible(
    IDirectorioDestinosCartera directorioDestinos,
    IDirectorioEquipoCoordinador equipoCoordinador,
    IOperacionesQueryContext operaciones,
    ITenantsQueryContext tenants,
    IEmpresasQueryContext empresas,
    ITenantActual tenantActual)
{
    // Application no puede referenciar Infrastructure.Identity.Roles: mismo motivo que en AutorizacionEscrituraBehavior.
    private const string RolAdministrador = "Administrador";
    private const string RolDireccionCae = "DireccionCae";
    private const string RolCoordinadorCae = "CoordinadorCae";
    private const string RolGestorCae = "GestorCae";

    /// <returns><c>null</c> si puede atenderlo; si no, por qué.</returns>
    public async Task<MotivoResponsableNoElegible?> EvaluarAsync(
        Guid usuarioId, ConexionIntegracion buzon, CancellationToken cancellationToken) =>
        (await EvaluarAsync(usuarioId, [buzon], cancellationToken))[buzon.Id];

    /// <summary>
    /// La misma regla para varios buzones a la vez: la cuenta, su acceso y su alcance sobre cada Cliente empresarial se
    /// leen una sola vez, no una por buzón. Es lo que usa el selector de Responsable, que pregunta por buzones × cuentas.
    /// </summary>
    /// <returns>Por buzón (su Id), <c>null</c> si puede atenderlo; si no, por qué.</returns>
    public Task<IReadOnlyDictionary<Guid, MotivoResponsableNoElegible?>> EvaluarAsync(
        Guid usuarioId, IReadOnlyCollection<ConexionIntegracion> buzones, CancellationToken cancellationToken) =>
        EvaluarConsultasAsync(usuarioId, buzones.Select(b => new Consulta(b.Id, b.ClienteId)).ToList(), cancellationToken);

    /// <summary>
    /// La misma regla para una conversación cuyo Cliente empresarial no tiene por qué ser el de su conexión: en una línea de
    /// WhatsApp lo dice el contacto conocido. <c>null</c>: todavía sin identificar, así que va a la cola de triaje y solo
    /// puede atenderla quien la ve, con el criterio de <see cref="IAlcanceDatosService.TriajeVisibleAsync"/>: Administrador
    /// y Dirección CAE por su rol, y Coordinador CAE y Gestor CAE solo con un ámbito efectivo del Tenant entero. Consulta
    /// la ve, pero no gestiona. La Sesión Privilegiada y la lente de demo no cuentan: se pregunta por un tercero.
    /// </summary>
    /// <param name="retenido">
    /// El equipo cuya cartera retiene la transacción en curso (<see cref="ElegibilidadRetenida"/>): quien se incorpore después no
    /// cuenta, porque la suya podría retirarse antes de confirmar.
    /// </param>
    /// <returns><c>null</c> si puede atenderla; si no, por qué.</returns>
    public async Task<MotivoResponsableNoElegible?> EvaluarParaClienteEmpresarialAsync(
        Guid usuarioId, Guid? clienteEmpresarial, CancellationToken cancellationToken, EquipoBloqueado? retenido = null) =>
        (await EvaluarConsultasAsync(
            usuarioId, [new Consulta(Guid.Empty, clienteEmpresarial, EsConversacion: true)], cancellationToken, retenido))[Guid.Empty];

    /// <summary>
    /// Lo que se pregunta de una cuenta: con qué clave se responde y sobre qué Cliente empresarial. Sin él, un buzón solo
    /// pide el rol, y una conversación (<c>EsConversacion</c>) pide además ver la cola de triaje.
    /// </summary>
    private readonly record struct Consulta(Guid Clave, Guid? ClienteEmpresarial, bool EsConversacion = false);

    private async Task<IReadOnlyDictionary<Guid, MotivoResponsableNoElegible?>> EvaluarConsultasAsync(
        Guid usuarioId, IReadOnlyCollection<Consulta> consultas, CancellationToken cancellationToken, EquipoBloqueado? retenido = null)
    {
        var resultado = new Dictionary<Guid, MotivoResponsableNoElegible?>();
        void Todos(MotivoResponsableNoElegible? motivo)
        {
            foreach (var consulta in consultas) resultado[consulta.Clave] = motivo;
        }

        var destino = await directorioDestinos.ObtenerAsync(usuarioId, cancellationToken);
        if (destino is null)
        {
            Todos(MotivoResponsableNoElegible.NoAlcanzable);
            return resultado;
        }
        if (!destino.Activa)
        {
            Todos(MotivoResponsableNoElegible.Desactivado);
            return resultado;
        }

        var ahora = DateTime.UtcNow;
        var acceso = await ResolverAccesoAsync(usuarioId, destino, ahora, cancellationToken);

        switch (acceso.Rol)
        {
            case RolAdministrador or RolDireccionCae:
                Todos(null);
                return resultado;
            case RolCoordinadorCae or RolGestorCae:
                break;
            default:
                Todos(MotivoResponsableNoElegible.RolSinGestion);
                return resultado;
        }

        IReadOnlyList<Guid?>? ambitos = null;
        var alcancePorCliente = new Dictionary<Guid, bool>();
        foreach (var consulta in consultas)
        {
            if (consulta is { ClienteEmpresarial: null, EsConversacion: false })
            {
                resultado[consulta.Clave] = null;
                continue;
            }

            ambitos ??= await AmbitosEfectivosAsync(usuarioId, destino, acceso, ahora, retenido, cancellationToken);
            var elTenantEntero = ambitos.Contains(null);

            if (consulta.ClienteEmpresarial is not { } clienteEmpresarial)
            {
                resultado[consulta.Clave] = elTenantEntero ? null : MotivoResponsableNoElegible.SinAccesoATriaje;
                continue;
            }

            // Basta un ámbito del Tenant entero para que sea ese el alcance, también si otra cartera nombra esta Empresa:
            // AlcanceDatosService.ObtenerCarteraAsync no suma las listas a una cartera universal.
            if (!alcancePorCliente.TryGetValue(clienteEmpresarial, out var alcanza))
                alcancePorCliente[clienteEmpresarial] = alcanza = elTenantEntero
                    ? await EsClienteEmpresarialAsync(clienteEmpresarial, cancellationToken)
                    : ambitos.Contains(clienteEmpresarial);

            resultado[consulta.Clave] = alcanza ? null : MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa;
        }

        return resultado;
    }

    /// <summary>El rol con el que la cuenta entraría en el Tenant activo, y si entraría por una operación entera.</summary>
    private readonly record struct AccesoEfectivo(string? Rol, bool TenantEnteroPorOperacion = false);

    /// <summary>
    /// <see cref="TenantsBeneficiariosAutorizados.OperacionesQueAutorizan"/> desde la posición de propietario: la vía de
    /// Operación, si autoriza, manda sobre la heredada, también cuando discrepan los dos roles.
    /// </summary>
    private async Task<AccesoEfectivo> ResolverAccesoAsync(
        Guid usuarioId, DestinoCartera destino, DateTime ahora, CancellationToken cancellationToken)
    {
        if (!destino.EsOperadorDelegado) return new(destino.RolEfectivo);

        if (destino.PerfilDeOrigen is not { } perfil
            || tenantActual.TenantId is not { } propietarioTenantId
            || destino.TenantOrigenId is not { } operadorTenantId)
            return new(null);

        if (TenantsBeneficiariosAutorizados.RolesConAccesoPorOperacion.Contains(perfil)
            && await TenantsBeneficiariosAutorizados.OperaElTenantEnteroAsync(
                operaciones, tenants, operadorTenantId, propietarioTenantId, ahora, cancellationToken))
            return new(perfil, TenantEnteroPorOperacion: true);

        if (perfil == TenantsBeneficiariosAutorizados.RolAcotadoPorCartera
            && await TenantsBeneficiariosAutorizados.CarterasPorOperacion(operaciones, tenants, usuarioId, operadorTenantId, ahora)
                .AnyAsync(v => v.Operacion.PropietarioTenantId == propietarioTenantId, cancellationToken))
            return new(perfil);

        // Vía heredada: el rol guardado, con la lista blanca de CurrentUserService.ResolverRolViaHeredadaAsync.
        return new(destino.RolEfectivo is { } guardado
                   && TenantsBeneficiariosAutorizados.RolesDelegablesPorOperacion.Contains(guardado)
            ? guardado
            : null);
    }

    /// <summary>
    /// Con qué ámbitos alcanza el Tenant activo un Coordinador CAE o un Gestor CAE: <c>null</c> es el Tenant entero y un
    /// valor, el Cliente empresarial al que se acota. Sin ninguno, no alcanza nada.
    /// </summary>
    private async Task<IReadOnlyList<Guid?>> AmbitosEfectivosAsync(
        Guid usuarioId, DestinoCartera destino, AccesoEfectivo acceso, DateTime ahora, EquipoBloqueado? retenido,
        CancellationToken cancellationToken)
    {
        // Decisión del 2026-10-20: en un Tenant beneficiario, el Coordinador CAE de la organización que lo opera
        // entero lo alcanza sin cartera (AlcanceDatosService.ObtenerAlcanceRealAsync).
        if (acceso.TenantEnteroPorOperacion)
            return [null];

        if (tenantActual.TenantId is not { } propietarioTenantId || destino.TenantOrigenId is not { } operadorTenantId)
            return [];

        // El equipo se lee desde su Tenant: el de un Coordinador CAE externo no es legible aquí, y sin él solo
        // cuenta su propia cartera. Las cuentas desactivadas del equipo también cuentan, como en
        // AlcanceDatosService.ObtenerCarteraParaCoordinadorAsync.
        IReadOnlyCollection<Guid> personas = [usuarioId];
        if (acceso.Rol == RolCoordinadorCae && !destino.EsOperadorDelegado)
        {
            var equipo = (await equipoCoordinador.ObtenerEquipoAsync(usuarioId, cancellationToken)).Select(m => m.Id).ToList();
            personas = [usuarioId, .. retenido?.Acotar(equipo) ?? equipo];
        }

        return await TenantsBeneficiariosAutorizados.AmbitosEfectivosDeCarteraAsync(
            operaciones, tenants, personas, propietarioTenantId, operadorTenantId, ahora, cancellationToken);
    }

    // El Tenant entero de AlcanceDatosService.ObtenerClienteIdsVisiblesAsync: una Empresa sin el discriminador no
    // está en esa lista, aunque la Asignación cubra todo el Tenant.
    private Task<bool> EsClienteEmpresarialAsync(Guid empresa, CancellationToken cancellationToken) =>
        empresas.Empresas.AnyAsync(e => e.Id == empresa && e.EsCritico != null, cancellationToken);
}
