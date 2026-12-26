using CaeManager.Application.Clientes;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Usuarios;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Tenants;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Integraciones;

/// <summary>Monta la clase real con dobles en memoria: las demás pruebas de buzón no replican su regla.</summary>
public static class ResponsableBuzonElegibleDePrueba
{
    public static ResponsableBuzonElegible Con(
        DestinoCartera? destino, IOperacionesQueryContext? operaciones = null, Guid? tenantActual = null,
        IReadOnlyList<Guid>? equipo = null, IEmpresasQueryContext? empresas = null, ITenantsQueryContext? tenants = null)
    {
        operaciones ??= new OperacionesEnMemoria([], []);
        return new(new DirectorioDestinosCarteraFalso(destino), new EquipoFalso(equipo ?? []),
            operaciones, tenants ?? DelegacionesEnMemoria.VigentesDe(operaciones), empresas ?? new EmpresasQueryContextFalso(),
            new TenantActualFijo(tenantActual));
    }

    /// <summary>Con varias cuentas distintas a la vez, para quien elige entre ellas.</summary>
    public static ResponsableBuzonElegible ConCuentas(
        IDirectorioDestinosCartera cuentas, IOperacionesQueryContext? operaciones = null, Guid? tenantActual = null,
        IEmpresasQueryContext? empresas = null)
    {
        operaciones ??= new OperacionesEnMemoria([], []);
        return new(cuentas, new EquipoFalso([]), operaciones, DelegacionesEnMemoria.VigentesDe(operaciones),
            empresas ?? new EmpresasQueryContextFalso(), new TenantActualFijo(tenantActual));
    }

    /// <summary>La misma regla reteniendo el acceso, como al guardar una asignación.</summary>
    public static ElegibilidadRetenida Reteniendo(
        IDirectorioDestinosCartera cuentas, ResponsableBuzonElegible elegibilidad, BloqueoDeCuentaFalso? bloqueo = null) =>
        new(cuentas, bloqueo ?? new BloqueoDeCuentaFalso(), elegibilidad);

    public static Empresa ClienteEmpresarial() => Empresa.CrearComoCliente("Montajes Springfield", "B12345674", false, null, null);

    /// <summary>Una Empresa del Tenant que no es Cliente empresarial: <c>EsCritico</c> queda sin informar.</summary>
    public static Empresa SinDiscriminador() => Empresa.CrearComoSubcontrata("Transportes Shelbyville", null, "Estandar");

    public static EmpresasQueryContextFalso EmpresasDelTenant(params Empresa[] empresas)
    {
        var contexto = new EmpresasQueryContextFalso();
        contexto.ListaEmpresas.AddRange(empresas);
        return contexto;
    }

    /// <summary>Las asignaciones nacen Programadas si su inicio es pasado: se activan como en producción.</summary>
    public static T Vigente<T>(T asignacion) where T : class
    {
        typeof(T).GetProperty("Estado")!.SetValue(asignacion, EstadoAsignacion.Vigente);
        return asignacion;
    }

    /// <summary>Una Asignación de Cartera universal bajo la raíz del Tenant propietario.</summary>
    public static OperacionesEnMemoria CarteraUniversal(Guid propietarioTenantId, Guid usuarioId)
    {
        var ahora = DateTime.UtcNow;
        var raiz = Vigente(AsignacionOperacion.Raiz(propietarioTenantId, ServicioCae.Outbound, ahora.AddDays(-30), ahora));
        var cartera = Vigente(AsignacionCartera.Interna(raiz, usuarioId, AmbitoAsignacion.Universal, ahora.AddDays(-1), null, ahora));
        return new OperacionesEnMemoria([raiz], [cartera]);
    }

    /// <summary>Una Asignación de Operación del Tenant entero a un Operador CAE externo, sin ninguna cartera.</summary>
    public static OperacionesEnMemoria OperacionUniversal(Guid propietarioTenantId, Guid operadorTenantId)
    {
        var ahora = DateTime.UtcNow;
        return new OperacionesEnMemoria(
            [Vigente(AsignacionOperacion.Externa(
                propietarioTenantId, operadorTenantId, ServicioCae.Outbound, AmbitoAsignacion.Universal,
                ahora.AddDays(-30), null, ahora))],
            []);
    }

    private sealed class EquipoFalso(IReadOnlyList<Guid> equipo) : IDirectorioEquipoCoordinador
    {
        public Task<IReadOnlyList<MiembroDeEquipo>> ObtenerEquipoAsync(
            Guid coordinadorUsuarioId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MiembroDeEquipo>>(
                equipo.Select(id => new MiembroDeEquipo(id, "gestor@ejemplo.test", "Gestor", true, false)).ToList());
    }
}

/// <summary>Anota qué cuentas se retienen y deja que la prueba confirme un cambio de otra persona justo antes. Lo que retiene el real lo mide la integración.</summary>
public sealed class BloqueoDeCuentaFalso : IBloqueoAccesoEfectivo
{
    public List<(Guid Usuario, Guid TenantOrigen)> Retenidas { get; } = [];

    public Action<Guid>? AntesDeRetener { get; set; }

    /// <summary>Alguien está cambiando el acceso de cualquier cuenta y no termina.</summary>
    public bool CambioEnCurso { get; set; }

    /// <summary>El equipo que queda retenido, además de la cuenta.</summary>
    public IReadOnlyList<Guid> Equipo { get; set; } = [];

    public Task<Result<EquipoBloqueado>> BloquearAsync(CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("La cuenta que se retiene es la de quien va a atender, no la de la sesión.");

    public Task<Result<EquipoBloqueado>> BloquearCuentaAsync(
        Guid usuarioId, Guid tenantOrigenId, CancellationToken cancellationToken = default)
    {
        AntesDeRetener?.Invoke(usuarioId);
        Retenidas.Add((usuarioId, tenantOrigenId));
        return Task.FromResult(CambioEnCurso
            ? Result.Fallo<EquipoBloqueado>(BloqueoAccesoEfectivoErrores.EsperaAgotada)
            : new EquipoBloqueado(usuarioId, new HashSet<Guid>([usuarioId, .. Equipo])));
    }
}

/// <summary>Las cuentas del Tenant: todas activas y con el rol Administrador salvo las que la prueba declare distintas.</summary>
public sealed class CuentasActivasSalvo : IDirectorioDestinosCartera
{
    /// <summary><c>null</c>: la cuenta no es alcanzable desde el Tenant activo.</summary>
    public Dictionary<Guid, DestinoCartera?> Distintas { get; } = [];

    /// <summary>Con él, ninguna cuenta se puede leer, o solo <see cref="SoloFallaAlLeer"/> si se indica.</summary>
    public Exception? FalloAlLeer { get; set; }

    public Guid? SoloFallaAlLeer { get; set; }

    public Task<DestinoCartera?> ObtenerAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
        FalloAlLeer is { } fallo && (SoloFallaAlLeer ?? usuarioId) == usuarioId ? Task.FromException<DestinoCartera?>(fallo) : Task.FromResult(Distintas.TryGetValue(usuarioId, out var cuenta) ? cuenta : new DestinoCartera(true, "Administrador", null, false));
}

/// <summary>
/// DelegacionesTenant de Operador CAE externo en memoria: la vía de Operación de
/// <see cref="TenantsBeneficiariosAutorizados.CarterasPorOperacionDeLaOrganizacion"/> exige la del par activa y sin
/// caducar (opción A, PR #2223).
/// </summary>
public static class DelegacionesEnMemoria
{
    /// <summary>Una delegación activa y sin caducidad por cada par.</summary>
    public static Comercial.TenantsQueryContextFalso Vigente(Guid operadorTenantId, Guid propietarioTenantId)
    {
        var contexto = new Comercial.TenantsQueryContextFalso();
        contexto.ListaDelegacionesTenant.Add(new DelegacionTenant(operadorTenantId, propietarioTenantId));
        return contexto;
    }

    /// <summary>Una delegación activa y sin caducidad por cada par externo de las operaciones del contexto.</summary>
    public static Comercial.TenantsQueryContextFalso VigentesDe(IOperacionesQueryContext operaciones)
    {
        var contexto = new Comercial.TenantsQueryContextFalso();
        contexto.ListaDelegacionesTenant.AddRange(operaciones.AsignacionesOperacion.AsEnumerable()
            .Where(o => o.PropietarioTenantId != o.OperadorTenantId)
            .Select(o => (o.OperadorTenantId, o.PropietarioTenantId))
            .Distinct()
            .Select(par => new DelegacionTenant(par.OperadorTenantId, par.PropietarioTenantId)));
        return contexto;
    }
}

/// <summary>
/// Catálogos de asignación en memoria. Sin <paramref name="delegaciones"/>, cada Asignación de Operación externa
/// sin origen nace aquí de una DelegacionTenant de Operador CAE externo de su par, activa (la que en la base de
/// datos le pondría el writer): las pruebas que no tratan de la procedencia no tienen que construirla. Las que sí
/// la tratan pasan sus delegaciones y fijan el origen ellas mismas, y entonces no se añade ninguna.
/// </summary>
public sealed class OperacionesEnMemoria(
    IEnumerable<AsignacionOperacion> operaciones, IEnumerable<AsignacionCartera> carteras,
    IEnumerable<DelegacionTenant>? delegaciones = null)
    : IOperacionesQueryContext
{
    private readonly List<AsignacionOperacion> _operaciones = operaciones.ToList();
    private readonly List<DelegacionTenant> _delegaciones = delegaciones?.ToList() ?? AmpararPorDefecto(operaciones);

    /// <summary>
    /// Para los contextos falsos que no tratan de la procedencia: ampara cada operación externa todavía sin origen
    /// con una delegación nueva de su par, la acumula en <paramref name="acumuladas"/> y devuelve todas. Se llama en
    /// cada lectura, así que también ampara las operaciones que la prueba añada después.
    /// </summary>
    public static IQueryable<DelegacionTenant> AmparoPorDefecto(
        IEnumerable<AsignacionOperacion> operaciones, List<DelegacionTenant> acumuladas)
    {
        acumuladas.AddRange(AmpararPorDefecto(operaciones).Where(d => !acumuladas.Contains(d)));
        return new TestAsyncQueryable<DelegacionTenant>(acumuladas.AsQueryable());
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AsignacionOperacion, DelegacionTenant>
        AmparoDeCadaOperacion = new();

    private static List<DelegacionTenant> AmpararPorDefecto(IEnumerable<AsignacionOperacion> operaciones)
    {
        // La misma operación puede pasar por varios contextos de una prueba: la delegación que la amparó en el
        // primero la sigue amparando en los siguientes.
        var creadas = new List<DelegacionTenant>();
        foreach (var operacion in operaciones.Where(o => !o.EsOperacionInterna))
        {
            if (operacion.OrigenId is null)
            {
                var delegacion = new DelegacionTenant(operacion.OperadorTenantId, operacion.PropietarioTenantId);
                operacion.FijarOrigen(delegacion);
                AmparoDeCadaOperacion.Add(operacion, delegacion);
                creadas.Add(delegacion);
            }
            else if (AmparoDeCadaOperacion.TryGetValue(operacion, out var anterior))
            {
                creadas.Add(anterior);
            }
        }

        return creadas.Distinct().ToList();
    }

    public IQueryable<DelegacionTenant> DelegacionesTenant =>
        new TestAsyncQueryable<DelegacionTenant>(_delegaciones.AsQueryable());

    public IQueryable<AsignacionOperacion> AsignacionesOperacion =>
        new TestAsyncQueryable<AsignacionOperacion>(_operaciones.AsQueryable());

    public IQueryable<Guid> TenantsSuspendidosIds => new List<Guid>().AsQueryable();
    public IQueryable<AsignacionCartera> AsignacionesCartera =>
        new TestAsyncQueryable<AsignacionCartera>(carteras.AsQueryable());
}

public class ResponsableBuzonElegibleTests
{
    private static readonly Guid Propietario = Guid.NewGuid();
    private static readonly Guid OperadorExterno = Guid.NewGuid();
    private static readonly EmpresasQueryContextFalso EmpresasDelTenant = ResponsableBuzonElegibleDePrueba.EmpresasDelTenant(
        ResponsableBuzonElegibleDePrueba.ClienteEmpresarial(), ResponsableBuzonElegibleDePrueba.SinDiscriminador());
    private static readonly Guid Empresa = EmpresasDelTenant.ListaEmpresas[0].Id;
    private static readonly Guid EmpresaSinDiscriminador = EmpresasDelTenant.ListaEmpresas[1].Id;
    private static readonly Guid Gestor = Guid.NewGuid();
    private static readonly DateTime Ahora = DateTime.UtcNow;

    private static DestinoCartera Propio(string? rol) => new(true, rol, null, false, Propietario);

    private static DestinoCartera Delegado(string? rol) => Delegado(guardado: rol, perfil: rol);

    private static DestinoCartera Delegado(string? guardado, string? perfil) =>
        new(true, guardado, null, true, OperadorExterno, perfil);

    private static T Vigente<T>(T asignacion) where T : class => ResponsableBuzonElegibleDePrueba.Vigente(asignacion);

    private static AsignacionOperacion Raiz(Guid? propietario = null) =>
        Vigente(AsignacionOperacion.Raiz(propietario ?? Propietario, ServicioCae.Outbound, Ahora.AddDays(-30), Ahora));

    private static AsignacionOperacion Externa(AmbitoAsignacion ambito, DateTime? hasta = null) =>
        Vigente(AsignacionOperacion.Externa(
            Propietario, OperadorExterno, ServicioCae.Outbound, ambito, Ahora.AddDays(-30), hasta, Ahora));

    private static AsignacionCartera Interna(
        AsignacionOperacion raiz, Guid usuario, AmbitoAsignacion? ambito = null, DateTime? hasta = null) =>
        Vigente(AsignacionCartera.Interna(
            raiz, usuario, ambito ?? AmbitoAsignacion.Universal, Ahora.AddDays(-10), hasta, Ahora));

    private static AsignacionCartera Externa(AsignacionOperacion operacion, Guid usuario) =>
        Vigente(AsignacionCartera.Externa(
            operacion, usuario, "GestorCae", AmbitoAsignacion.Universal, Ahora.AddDays(-10), null, Ahora));

    private static ConexionIntegracion Buzon(Guid? empresa) => new("cae@ejemplo.test", "Buzón CAE", empresa);

    private static Task<MotivoResponsableNoElegible?> EvaluarAsync(
        DestinoCartera? destino, IEnumerable<AsignacionOperacion>? operaciones = null,
        IEnumerable<AsignacionCartera>? carteras = null, Guid? cliente = null, bool conEmpresa = true,
        IReadOnlyList<Guid>? equipo = null) =>
        ResponsableBuzonElegibleDePrueba
            .Con(destino, new OperacionesEnMemoria(operaciones ?? [], carteras ?? []), Propietario, equipo, EmpresasDelTenant)
            .EvaluarAsync(Gestor, Buzon(conEmpresa ? cliente ?? Empresa : null), default);

    [Fact]
    public async Task Una_cuenta_no_alcanzable_desde_el_Tenant_no_es_elegible()
    {
        (await EvaluarAsync(null)).Should().Be(MotivoResponsableNoElegible.NoAlcanzable);
    }

    [Fact]
    public async Task Una_cuenta_desactivada_no_es_elegible_ni_con_rol_de_Administrador()
    {
        (await EvaluarAsync(Propio("Administrador") with { Activa = false }))
            .Should().Be(MotivoResponsableNoElegible.Desactivado);
    }

    [Theory]
    [InlineData("Cliente")]
    [InlineData("Consulta")]
    [InlineData(null)]
    public async Task Un_rol_sin_gestion_no_es_elegible_ni_en_un_buzon_sin_Empresa(string? rol)
    {
        var raiz = Raiz();
        var cartera = Interna(raiz, Gestor);

        (await EvaluarAsync(Propio(rol), [raiz], [cartera])).Should().Be(MotivoResponsableNoElegible.RolSinGestion);
        (await EvaluarAsync(Propio(rol), [raiz], [cartera], conEmpresa: false))
            .Should().Be(MotivoResponsableNoElegible.RolSinGestion);
    }

    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    public async Task Administrador_y_Direccion_CAE_atienden_por_su_rol_sin_cartera(string rol)
    {
        (await EvaluarAsync(Propio(rol))).Should().BeNull();
    }

    // AlcanceDatosService.ClienteVisibleAsync: con acceso total no hay lista y no se mira el discriminador.
    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    public async Task Administrador_y_Direccion_CAE_no_dependen_del_discriminador_de_la_Empresa(string rol)
    {
        (await EvaluarAsync(Propio(rol), cliente: EmpresaSinDiscriminador)).Should().BeNull();
    }

    // Los dos sentidos en que el rol guardado discrepa del perfil de origen: por la vía de Operación rige el perfil.
    [Fact]
    public async Task Un_Gestor_CAE_en_origen_con_rol_guardado_Coordinador_CAE_no_alcanza_por_la_operacion_universal()
    {
        var universal = Externa(AmbitoAsignacion.Universal);
        var clienteB = Guid.NewGuid();
        var soloB = Externa(AmbitoAsignacion.DeRelacionCliente(clienteB));
        var cartera = Externa(soloB, Gestor);
        var destino = Delegado(guardado: "CoordinadorCae", perfil: "GestorCae");

        (await EvaluarAsync(destino, [universal, soloB], [cartera], cliente: Empresa))
            .Should().Be(MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa);
        (await EvaluarAsync(destino, [universal, soloB], [cartera], cliente: clienteB)).Should().BeNull();
    }

    [Fact]
    public async Task Un_Gestor_CAE_en_origen_sin_cartera_no_alcanza_aunque_su_rol_guardado_sea_Coordinador_CAE()
    {
        (await EvaluarAsync(
                Delegado(guardado: "CoordinadorCae", perfil: "GestorCae"), [Externa(AmbitoAsignacion.Universal)]))
            .Should().Be(MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa);
    }

    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    public async Task Con_operacion_universal_el_perfil_de_origen_de_acceso_total_manda_sobre_el_rol_guardado(string perfil)
    {
        var destino = Delegado(guardado: "GestorCae", perfil);

        (await EvaluarAsync(destino, [Externa(AmbitoAsignacion.Universal)], cliente: EmpresaSinDiscriminador)).Should().BeNull();
        (await EvaluarAsync(destino, [Externa(AmbitoAsignacion.DeRelacionCliente(Empresa))]))
            .Should().Be(MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa, "sin operación entera rige el rol guardado");
    }

    [Fact]
    public async Task Con_operacion_universal_un_perfil_de_origen_Consulta_no_atiende_aunque_su_rol_guardado_gestione()
    {
        (await EvaluarAsync(Delegado(guardado: "GestorCae", perfil: "Consulta"), [Externa(AmbitoAsignacion.Universal)]))
            .Should().Be(MotivoResponsableNoElegible.RolSinGestion);
    }

    [Fact]
    public async Task Con_operacion_universal_un_Coordinador_CAE_en_origen_atiende_aunque_su_rol_guardado_sea_Consulta()
    {
        (await EvaluarAsync(Delegado(guardado: "Consulta", perfil: "CoordinadorCae"), [Externa(AmbitoAsignacion.Universal)]))
            .Should().BeNull();
    }

    private static AsignacionOperacion ExternaInbound() =>
        Vigente(AsignacionOperacion.Externa(
            Propietario, OperadorExterno, ServicioCae.Inbound, AmbitoAsignacion.Universal, Ahora.AddDays(-30), null, Ahora));

    /// <summary>
    /// La vía de Operación es la de <c>TenantsBeneficiariosAutorizados.OperacionesQueAutorizan</c>, también en el
    /// servicio: una operación Inbound del Tenant entero no da al perfil de origen la entrada de Outbound.
    /// </summary>
    [Fact]
    public async Task Una_operacion_Inbound_del_Tenant_entero_no_hace_atender_al_perfil_de_origen_de_acceso_total()
    {
        (await EvaluarAsync(Delegado(guardado: "Consulta", perfil: "Administrador"), [ExternaInbound()]))
            .Should().Be(MotivoResponsableNoElegible.RolSinGestion, "sin vía de Operación rige el rol guardado, Consulta");
    }

    [Fact]
    public async Task Una_cartera_bajo_una_operacion_Inbound_no_hace_atender_al_Gestor_CAE_en_origen()
    {
        var inbound = ExternaInbound();
        (await EvaluarAsync(Delegado(guardado: "Consulta", perfil: "GestorCae"), [inbound], [Externa(inbound, Gestor)]))
            .Should().Be(MotivoResponsableNoElegible.RolSinGestion, "sin vía de Operación rige el rol guardado, Consulta");
    }

    /// <summary>
    /// Hallazgo de Codex sobre B-02a: con una Outbound acotada a un Cliente empresarial y una Inbound del Tenant
    /// entero concurrentes, las dos con cartera, el alcance del buzón es el de la Outbound. Si la Inbound contara,
    /// su ámbito del Tenant entero haría alcanzable cualquier Cliente empresarial del Tenant.
    /// </summary>
    [Fact]
    public async Task Una_Inbound_del_Tenant_entero_no_amplia_el_alcance_de_una_Outbound_acotada_en_el_buzon()
    {
        var clienteB = Guid.NewGuid();
        var outboundAcotada = Externa(AmbitoAsignacion.DeRelacionCliente(clienteB));
        var inbound = ExternaInbound();
        var destino = Delegado("GestorCae");
        AsignacionOperacion[] operaciones = [outboundAcotada, inbound];
        AsignacionCartera[] carteras = [Externa(outboundAcotada, Gestor), Externa(inbound, Gestor)];

        (await EvaluarAsync(destino, operaciones, carteras, cliente: Empresa))
            .Should().Be(MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa,
                "la Inbound del Tenant entero no convierte en entero el ámbito de Outbound");
        (await EvaluarAsync(destino, operaciones, carteras, cliente: clienteB)).Should().BeNull(
            "el Cliente empresarial de la Outbound sigue alcanzable");
    }

    /// <summary>
    /// Lo mismo para un perfil de acceso total sin cartera: la Inbound del Tenant entero no le da la vía sin
    /// cartera aunque haya una Outbound acotada, y sin vía de Operación rige el rol guardado.
    /// </summary>
    [Fact]
    public async Task Una_Inbound_del_Tenant_entero_no_abre_la_via_sin_cartera_junto_a_una_Outbound_acotada()
    {
        var outboundAcotada = Externa(AmbitoAsignacion.DeRelacionCliente(Guid.NewGuid()));

        (await EvaluarAsync(Delegado(guardado: "GestorCae", perfil: "Administrador"), [outboundAcotada, ExternaInbound()],
                cliente: Empresa))
            .Should().Be(MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa,
                "sin operación entera de Outbound rige el rol guardado, y el Gestor CAE no tiene cartera");
    }

    [Fact]
    public async Task Con_cartera_un_Gestor_CAE_en_origen_atiende_aunque_su_rol_guardado_sea_Consulta()
    {
        var operacion = Externa(AmbitoAsignacion.Universal);

        (await EvaluarAsync(Delegado(guardado: "Consulta", perfil: "GestorCae"), [operacion], [Externa(operacion, Gestor)]))
            .Should().BeNull();
    }

    [Fact]
    public async Task Sin_via_de_Operacion_rige_el_rol_guardado_de_la_via_heredada()
    {
        var acotada = Externa(AmbitoAsignacion.DeRelacionCliente(Empresa));

        (await EvaluarAsync(Delegado(guardado: "Consulta", perfil: "CoordinadorCae"), [acotada]))
            .Should().Be(MotivoResponsableNoElegible.RolSinGestion);
    }

    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    public async Task Un_rol_guardado_de_Propiedad_no_concede_nada_por_la_via_heredada(string guardado)
    {
        (await EvaluarAsync(Delegado(guardado, perfil: "GestorCae"), cliente: EmpresaSinDiscriminador))
            .Should().Be(MotivoResponsableNoElegible.RolSinGestion);
    }

    [Fact]
    public async Task Sin_perfil_de_origen_una_cuenta_delegada_no_atiende_ni_con_cartera_ni_en_un_buzon_sin_Empresa()
    {
        var operacion = Externa(AmbitoAsignacion.Universal);
        var cartera = Externa(operacion, Gestor);
        var destino = Delegado(guardado: "CoordinadorCae", perfil: null);

        (await EvaluarAsync(destino, [operacion], [cartera])).Should().Be(MotivoResponsableNoElegible.RolSinGestion);
        (await EvaluarAsync(destino, [operacion], [cartera], conEmpresa: false))
            .Should().Be(MotivoResponsableNoElegible.RolSinGestion);
    }

    [Theory]
    [InlineData("GestorCae")]
    [InlineData("CoordinadorCae")]
    public async Task En_un_buzon_sin_Empresa_decide_solo_el_rol(string rol)
    {
        (await EvaluarAsync(Propio(rol), conEmpresa: false)).Should().BeNull();
    }

    private static Task<MotivoResponsableNoElegible?> EvaluarSinClienteEmpresarialAsync(
        DestinoCartera? destino, IEnumerable<AsignacionOperacion>? operaciones = null,
        IEnumerable<AsignacionCartera>? carteras = null, IReadOnlyList<Guid>? equipo = null) =>
        ResponsableBuzonElegibleDePrueba
            .Con(destino, new OperacionesEnMemoria(operaciones ?? [], carteras ?? []), Propietario, equipo, EmpresasDelTenant)
            .EvaluarParaClienteEmpresarialAsync(Gestor, null, default);

    /// <summary>
    /// Una conversación sin Cliente empresarial va a la cola de triaje: la atiende quien la ve (<c>AlcanceDatosService.TriajeVisibleAsync</c>).
    /// Al buzón sin Cliente empresarial le sigue bastando el rol: la prueba anterior.
    /// </summary>
    [Theory]
    [InlineData("GestorCae")]
    [InlineData("CoordinadorCae")]
    public async Task Una_conversacion_sin_Cliente_empresarial_pide_el_Tenant_entero_a_quien_alcanza_por_cartera(string rol)
    {
        var raiz = Raiz();
        var acotada = Externa(AmbitoAsignacion.DeRelacionCliente(Empresa));

        (await EvaluarSinClienteEmpresarialAsync(Propio(rol), [raiz])).Should().Be(
            MotivoResponsableNoElegible.SinAccesoATriaje, "sin Asignación de Cartera no alcanza nada");
        (await EvaluarSinClienteEmpresarialAsync(Delegado(rol), [acotada], [Externa(acotada, Gestor)])).Should().Be(
            MotivoResponsableNoElegible.SinAccesoATriaje, "un solo Cliente empresarial no es el Tenant entero");
        (await EvaluarSinClienteEmpresarialAsync(Propio(rol), [raiz], [Interna(raiz, Gestor)])).Should().BeNull();
    }

    [Fact]
    public async Task Una_conversacion_sin_Cliente_empresarial_la_atiende_un_Coordinador_CAE_por_su_equipo_o_por_la_operacion_del_Tenant_entero()
    {
        var raiz = Raiz();
        var gestora = Guid.NewGuid();

        (await EvaluarSinClienteEmpresarialAsync(Propio("CoordinadorCae"), [raiz], [Interna(raiz, gestora)], [gestora])).Should().BeNull();
        (await EvaluarSinClienteEmpresarialAsync(Delegado("CoordinadorCae"), [Externa(AmbitoAsignacion.Universal)])).Should().BeNull();
        (await EvaluarSinClienteEmpresarialAsync(Delegado("GestorCae"), [Externa(AmbitoAsignacion.Universal)]))
            .Should().Be(MotivoResponsableNoElegible.SinAccesoATriaje, "a un Gestor CAE la operación no le da alcance sin cartera");
    }

    /// <summary>La cartera de quien se incorpora al equipo después de retener podría retirarse antes de confirmar.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Al_confirmar_a_un_Coordinador_CAE_solo_cuenta_la_cartera_del_equipo_retenido(bool retenida)
    {
        var raiz = Raiz();
        var gestora = Guid.NewGuid();
        var coordinador = Propio("CoordinadorCae");
        var elegibilidad = ResponsableBuzonElegibleDePrueba.Con(
            coordinador, new OperacionesEnMemoria([raiz], [Interna(raiz, gestora)]), Propietario, [gestora], EmpresasDelTenant);
        var bloqueo = new BloqueoDeCuentaFalso { Equipo = retenida ? [gestora] : [] };

        var motivo = await ResponsableBuzonElegibleDePrueba
            .Reteniendo(new DirectorioDestinosCarteraFalso(coordinador), elegibilidad, bloqueo)
            .EvaluarParaClienteEmpresarialAsync(Gestor, Empresa, CancellationToken.None);

        motivo.Valor.Should().Be(retenida ? null : MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa);
    }

    [Theory]
    [InlineData("Administrador", null)]
    [InlineData("DireccionCae", null)]
    [InlineData("Consulta", MotivoResponsableNoElegible.RolSinGestion)]
    [InlineData("Cliente", MotivoResponsableNoElegible.RolSinGestion)]
    public async Task En_una_conversacion_sin_Cliente_empresarial_los_demas_roles_deciden_solos(
        string rol, MotivoResponsableNoElegible? esperado)
    {
        var raiz = Raiz();

        (await EvaluarSinClienteEmpresarialAsync(Propio(rol))).Should().Be(esperado);
        (await EvaluarSinClienteEmpresarialAsync(Propio(rol), [raiz], [Interna(raiz, Gestor)])).Should().Be(esperado);
    }

    [Fact]
    public async Task Un_Gestor_CAE_sin_cartera_no_atiende_un_buzon_de_una_Empresa()
    {
        (await EvaluarAsync(Propio("GestorCae"))).Should().Be(MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa);
    }

    [Fact]
    public async Task Un_Gestor_CAE_con_cartera_interna_vigente_atiende_el_buzon()
    {
        var raiz = Raiz();

        (await EvaluarAsync(Propio("GestorCae"), [raiz], [Interna(raiz, Gestor)])).Should().BeNull();
    }

    [Fact]
    public async Task Una_cartera_universal_no_alcanza_una_Empresa_sin_discriminador()
    {
        var raiz = Raiz();

        (await EvaluarAsync(Propio("GestorCae"), [raiz], [Interna(raiz, Gestor)], cliente: EmpresaSinDiscriminador))
            .Should().Be(MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa);
    }

    [Fact]
    public async Task La_cartera_universal_de_un_Gestor_CAE_delegado_solo_alcanza_Clientes_empresariales()
    {
        var operacion = Externa(AmbitoAsignacion.Universal);
        var cartera = Externa(operacion, Gestor);

        (await EvaluarAsync(Delegado("GestorCae"), [operacion], [cartera], cliente: Empresa)).Should().BeNull();
        (await EvaluarAsync(Delegado("GestorCae"), [operacion], [cartera], cliente: EmpresaSinDiscriminador))
            .Should().Be(MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa);
    }

    [Fact]
    public async Task Una_Empresa_que_no_se_puede_leer_no_se_da_por_alcanzable_bajo_cartera_universal()
    {
        var raiz = Raiz();

        (await EvaluarAsync(Propio("GestorCae"), [raiz], [Interna(raiz, Gestor)], cliente: Guid.NewGuid()))
            .Should().Be(MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa);
    }

    [Fact]
    public async Task Una_operacion_acotada_alcanza_la_Empresa_que_nombra_aunque_no_tenga_discriminador()
    {
        var operacion = Externa(AmbitoAsignacion.DeRelacionCliente(EmpresaSinDiscriminador));

        (await EvaluarAsync(Delegado("GestorCae"), [operacion], [Externa(operacion, Gestor)], cliente: EmpresaSinDiscriminador))
            .Should().BeNull();
    }

    [Fact]
    public async Task Con_una_cartera_universal_una_acotada_no_suma_la_Empresa_sin_discriminador()
    {
        var universal = Externa(AmbitoAsignacion.Universal);
        var acotada = Externa(AmbitoAsignacion.DeRelacionCliente(EmpresaSinDiscriminador));

        (await EvaluarAsync(
                Delegado("GestorCae"), [universal, acotada], [Externa(universal, Gestor), Externa(acotada, Gestor)],
                cliente: EmpresaSinDiscriminador))
            .Should().Be(MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa);
    }

    [Fact]
    public async Task Una_cartera_mal_formada_acotada_por_Cliente_empresarial_no_concede_nada()
    {
        var raiz = Raiz();
        var malFormada = Interna(raiz, Gestor);
        typeof(AsignacionCartera).GetProperty(nameof(AsignacionCartera.AmbitoRelacionClienteId))!.SetValue(malFormada, Empresa);

        (await EvaluarAsync(Propio("GestorCae"), [raiz], [malFormada]))
            .Should().Be(MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa);
    }

    [Fact]
    public async Task La_cartera_de_otra_persona_no_ampara_a_un_Gestor_CAE()
    {
        var raiz = Raiz();

        (await EvaluarAsync(Propio("GestorCae"), [raiz], [Interna(raiz, Guid.NewGuid())]))
            .Should().Be(MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa);
    }

    [Fact]
    public async Task Una_cartera_caducada_no_ampara()
    {
        var raiz = Raiz();

        (await EvaluarAsync(Propio("GestorCae"), [raiz], [Interna(raiz, Gestor, hasta: Ahora.AddDays(-1))]))
            .Should().Be(MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa);
    }

    [Fact]
    public async Task Una_cartera_programada_todavia_no_ampara()
    {
        var raiz = Raiz();
        var programada = AsignacionCartera.Interna(raiz, Gestor, AmbitoAsignacion.Universal, Ahora.AddDays(5), null, Ahora);

        (await EvaluarAsync(Propio("GestorCae"), [raiz], [programada]))
            .Should().Be(MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa);
    }

    [Fact]
    public async Task Una_dimension_diferida_de_la_cartera_no_concede_nada()
    {
        var raiz = Raiz();
        var porCentro = Interna(raiz, Gestor, new AmbitoAsignacion(CentroId: Guid.NewGuid()));

        (await EvaluarAsync(Propio("GestorCae"), [raiz], [porCentro]))
            .Should().Be(MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa);
    }

    [Fact]
    public async Task La_cartera_de_otro_Tenant_propietario_no_ampara()
    {
        var ajena = Raiz(Guid.NewGuid());

        (await EvaluarAsync(Propio("GestorCae"), [ajena], [Interna(ajena, Gestor)]))
            .Should().Be(MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa);
    }

    [Fact]
    public async Task Bajo_una_operacion_de_otro_operador_la_cartera_no_ampara()
    {
        var operacion = Externa(AmbitoAsignacion.Universal);

        // La cuenta es propia del Tenant: la Asignación de Operación la opera otra organización.
        (await EvaluarAsync(Propio("GestorCae"), [operacion], [Externa(operacion, Gestor)]))
            .Should().Be(MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa);
    }

    [Fact]
    public async Task Una_operacion_acotada_solo_alcanza_su_Cliente_empresarial()
    {
        var operacion = Externa(AmbitoAsignacion.DeRelacionCliente(Empresa));
        var cartera = Externa(operacion, Gestor);

        (await EvaluarAsync(Delegado("GestorCae"), [operacion], [cartera], cliente: Empresa)).Should().BeNull();
        (await EvaluarAsync(Delegado("GestorCae"), [operacion], [cartera], cliente: Guid.NewGuid()))
            .Should().Be(MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa);
    }

    [Fact]
    public async Task Una_operacion_caducada_no_ampara_su_cartera_vigente()
    {
        var operacion = Externa(AmbitoAsignacion.Universal, hasta: Ahora.AddDays(-1));

        (await EvaluarAsync(Delegado("GestorCae"), [operacion], [Externa(operacion, Gestor)]))
            .Should().Be(MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa);
    }

    [Fact]
    public async Task Un_Coordinador_CAE_atiende_por_la_cartera_de_su_equipo()
    {
        var raiz = Raiz();
        var gestora = Guid.NewGuid();
        var cartera = Interna(raiz, gestora);

        (await EvaluarAsync(Propio("CoordinadorCae"), [raiz], [cartera], equipo: [gestora])).Should().BeNull();
        (await EvaluarAsync(Propio("CoordinadorCae"), [raiz], [cartera]))
            .Should().Be(MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa);
    }

    [Fact]
    public async Task La_cartera_universal_de_su_equipo_no_lleva_al_Coordinador_CAE_a_una_Empresa_sin_discriminador()
    {
        var raiz = Raiz();
        var gestora = Guid.NewGuid();

        (await EvaluarAsync(
                Propio("CoordinadorCae"), [raiz], [Interna(raiz, gestora)], cliente: EmpresaSinDiscriminador, equipo: [gestora]))
            .Should().Be(MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa);
    }

    [Fact]
    public async Task Un_Coordinador_CAE_delegado_atiende_si_su_organizacion_opera_el_Tenant_entero()
    {
        (await EvaluarAsync(Delegado("CoordinadorCae"), [Externa(AmbitoAsignacion.Universal)])).Should().BeNull();
    }

    [Fact]
    public async Task Una_operacion_universal_no_lleva_al_Coordinador_CAE_delegado_a_una_Empresa_sin_discriminador()
    {
        (await EvaluarAsync(Delegado("CoordinadorCae"), [Externa(AmbitoAsignacion.Universal)], cliente: EmpresaSinDiscriminador))
            .Should().Be(MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa);
    }

    [Fact]
    public async Task Con_operacion_universal_una_cartera_acotada_no_suma_la_Empresa_sin_discriminador()
    {
        var universal = Externa(AmbitoAsignacion.Universal);
        var acotada = Externa(AmbitoAsignacion.DeRelacionCliente(EmpresaSinDiscriminador));

        (await EvaluarAsync(
                Delegado("CoordinadorCae"), [universal, acotada], [Externa(acotada, Gestor)], cliente: EmpresaSinDiscriminador))
            .Should().Be(MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa);
    }

    [Fact]
    public async Task Un_Coordinador_CAE_delegado_bajo_operacion_acotada_necesita_cartera()
    {
        var operacion = Externa(AmbitoAsignacion.DeRelacionCliente(Empresa));

        (await EvaluarAsync(Delegado("CoordinadorCae"), [operacion]))
            .Should().Be(MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa);
        (await EvaluarAsync(Delegado("CoordinadorCae"), [operacion], [Externa(operacion, Gestor)])).Should().BeNull();
    }

    [Fact]
    public async Task Un_Gestor_CAE_delegado_no_hereda_la_operacion_del_Tenant_entero_sin_cartera()
    {
        (await EvaluarAsync(Delegado("GestorCae"), [Externa(AmbitoAsignacion.Universal)]))
            .Should().Be(MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa);
    }

    [Fact]
    public async Task Sin_Tenant_activo_o_sin_Tenant_de_origen_falla_cerrado()
    {
        var raiz = Raiz();
        var operaciones = new OperacionesEnMemoria([raiz], [Interna(raiz, Gestor)]);

        (await ResponsableBuzonElegibleDePrueba.Con(Propio("GestorCae"), operaciones, tenantActual: null)
                .EvaluarAsync(Gestor, Buzon(Empresa), default))
            .Should().Be(MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa);
        (await ResponsableBuzonElegibleDePrueba.Con(Propio("GestorCae") with { TenantOrigenId = null }, operaciones, Propietario)
                .EvaluarAsync(Gestor, Buzon(Empresa), default))
            .Should().Be(MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa);
        (await ResponsableBuzonElegibleDePrueba.Con(Delegado("GestorCae"), operaciones, tenantActual: null)
                .EvaluarAsync(Gestor, Buzon(Empresa), default))
            .Should().Be(MotivoResponsableNoElegible.RolSinGestion);
        (await ResponsableBuzonElegibleDePrueba.Con(Delegado("GestorCae") with { TenantOrigenId = null }, operaciones, Propietario)
                .EvaluarAsync(Gestor, Buzon(Empresa), default))
            .Should().Be(MotivoResponsableNoElegible.RolSinGestion);
    }
}
