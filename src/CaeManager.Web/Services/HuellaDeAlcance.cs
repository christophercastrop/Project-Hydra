using CaeManager.Application.Common;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;

namespace CaeManager.Web.Services;

/// <summary>
/// Para quién y con qué alcance se pintó lo que enseña un circuito: la cuenta, su Tenant de origen y su rol efectivo, la
/// selección de organización, el papel activo, si Outbound está cerrado por el Producto Contratado y la cobertura de la
/// Asignación de Cartera. No autoriza nada: es una foto de lo que ya deciden los servicios de alcance, para saber si la
/// persona ha perdido algo desde entonces (<see cref="CubreA"/>).
/// </summary>
/// <param name="Autorizada">
/// La selección sigue autorizada; sin selección, siempre. Si no lo está, los datos que la siguen no se han leído.
/// </param>
/// <param name="Usuario">Un circuito que se reconecta puede traer otra cuenta.</param>
/// <param name="Clientes">
/// Clientes empresariales alcanzados; solo cuenta sin <paramref name="SinRecorte"/> ni <paramref name="TenantEntero"/>.
/// </param>
public sealed record HuellaDeAlcance(
    bool Autorizada, Guid? Usuario, Guid? TenantDeOrigen, string? Rol, Guid? Tenant, Guid? Operacion, Guid? SesionPrivilegiada, PapelActivo Papel, bool OutboundCerrado,
    bool SinRecorte, bool TenantEntero, IReadOnlySet<Guid> Clientes)
{
    /// <summary>
    /// Si este alcance es igual o mayor que <paramref name="anterior"/>. Otra cuenta, otro rol, otra selección u otro papel no
    /// son ni mayores ni menores: no lo cubren, y sin autorización no se cubre nada. La cobertura se ordena como <see cref="CoberturaDeAlcance"/>;
    /// dos conjuntos de Clientes empresariales se comparan por inclusión, no por tamaño.
    /// </summary>
    public bool CubreA(HuellaDeAlcance anterior)
    {
        ArgumentNullException.ThrowIfNull(anterior);
        return Autorizada
            && Usuario == anterior.Usuario
            && TenantDeOrigen == anterior.TenantDeOrigen
            && Rol == anterior.Rol
            && Tenant == anterior.Tenant
            && Operacion == anterior.Operacion
            && SesionPrivilegiada == anterior.SesionPrivilegiada
            && Papel == anterior.Papel
            && (!OutboundCerrado || anterior.OutboundCerrado)
            && CubreLaCarteraDe(anterior);
    }

    private bool CubreLaCarteraDe(HuellaDeAlcance anterior) =>
        SinRecorte
        || (!anterior.SinRecorte
            && (TenantEntero || (!anterior.TenantEntero && Clientes.IsSupersetOf(anterior.Clientes))));
}

/// <summary>
/// No se ha podido comprobar si la selección sigue autorizada. Va aparte de los demás fallos de la lectura: la página puede
/// estar enseñando datos de un Tenant que la persona ya no alcanza, así que se oculta, como hace el ciclo del circuito.
/// </summary>
public sealed class SeleccionSinComprobarException(Exception causa) : Exception("No se pudo comprobar la selección.", causa);

/// <summary>Lee la <see cref="HuellaDeAlcance"/> del circuito.</summary>
public interface ILectorHuellaDeAlcance
{
    /// <exception cref="SeleccionSinComprobarException">La comprobación de la selección ha fallado.</exception>
    /// <param name="descartarMemoria">Descarta antes lo memoizado en el circuito, para no leer un alcance anterior.</param>
    Task<HuellaDeAlcance> LeerAsync(bool descartarMemoria);
}

/// <summary>
/// Lee la huella con los mismos servicios que autorizan cada consulta. Todo va dentro de <see cref="PuertaAccesoDatos"/>: una
/// lectura en vuelo no vuelve a memoizar el alcance anterior después de descartarlo.
/// </summary>
public sealed class LectorHuellaDeAlcance(
    PuertaAccesoDatos puerta, IAlcanceDatosService alcance, IInvalidadorAlcance invalidador, IEnumerable<IMemoPorContexto> memos,
    IClienteActivoSeleccionado seleccion, ICurrentUserService usuario, ICriterioDeOutbound criterioDeOutbound,
    ITenantsQueryContext tenants, IOperacionesQueryContext operaciones, ISesionPrivilegiadaActual sesionPrivilegiada, ILectorCoberturaInbound coberturaInbound)
    : ILectorHuellaDeAlcance
{
    public Task<HuellaDeAlcance> LeerAsync(bool descartarMemoria) => puerta.EjecutarAsync(async () =>
    {
        if (descartarMemoria)
        {
            invalidador.Invalidar();
            foreach (var memo in memos) memo.Invalidar();
        }

        var tenant = seleccion.TenantIdSeleccionado;
        var operacion = seleccion.AsignacionOperacionIdSeleccionada;
        var sesion = seleccion.SesionPrivilegiadaIdSeleccionada;

        // La misma comprobación que el middleware y el ciclo del circuito: Asignación de Operación, vía heredada o Sesión
        // Privilegiada, esta última siempre contra la base. Sin selección no consulta nada. Si el encargo que eleva el rol
        // sigue siendo el mismo lo comprueba solo el ciclo; aquí se ve cuando cambia el rol efectivo.
        var autorizada = tenant is not { } seleccionado
            || await SigueAutorizadaAsync(seleccionado);
        var usuarioId = await usuario.ObtenerUsuarioActualIdAsync();
        var tenantDeOrigen = await usuario.ObtenerTenantOrigenIdAsync();

        // Una denegación es definitiva: si se siguiera leyendo, un fallo posterior la convertiría en «no se ha podido calcular».
        if (!autorizada)
            return new HuellaDeAlcance(false, usuarioId, tenantDeOrigen, null, tenant, operacion, sesion, PapelActivo.SinPapel,
                OutboundCerrado: true, SinRecorte: false, TenantEntero: false, new HashSet<Guid>());

        var rol = await usuario.ObtenerRolEfectivoAsync();
        var papel = await usuario.ObtenerPapelActivoAsync();
        var outboundCerrado = await criterioDeOutbound.CierraPorSoloInboundAsync(papel);

        // Con papel Inbound el alcance solo existe dentro de una petición de Inbound, y ese ámbito lo fija el pipeline.
        var cobertura = papel == PapelActivo.Inbound
            ? await coberturaInbound.LeerAsync(CancellationToken.None)
            : await CoberturaDeAlcance.LeerAsync(alcance, CancellationToken.None);
        return new HuellaDeAlcance(true, usuarioId, tenantDeOrigen, rol, tenant, operacion, sesion, papel, outboundCerrado,
            cobertura.SinRecorte, cobertura.TenantEntero, cobertura.Clientes.ToHashSet());
    }, puerta.AlCerrarse);

    /// <summary>Con los mismos intentos que el ciclo del circuito (<see cref="RevalidacionCircuitoActivoHandler"/>).</summary>
    private async Task<bool> SigueAutorizadaAsync(Guid seleccionado)
    {
        for (var intento = 1; ; intento++)
        {
            try
            {
                return await RevalidacionClienteActivoMiddleware.SigueAutorizadoAsync(
                    seleccion, usuario, tenants, operaciones, sesionPrivilegiada, seleccionado, CancellationToken.None);
            }
            catch (Exception) when (intento < RevalidacionCircuitoActivoHandler.IntentosPorCiclo && !puerta.Cerrada)
            {
                // Un fallo transitorio se repite una sola vez en el acto.
            }
            catch (Exception excepcion) when (!puerta.Cerrada)
            {
                throw new SeleccionSinComprobarException(excepcion);
            }
        }
    }
}
