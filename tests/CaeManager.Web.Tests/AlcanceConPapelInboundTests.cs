using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Plataforma;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// El alcance de <see cref="AlcanceDatosService"/> según el papel activo (B-02b y B-03). Con papel Inbound, y solo dentro
/// de una petición de Inbound (<see cref="AmbitoPeticionInbound"/>), los perfiles de organización del Operador CAE externo alcanzan el Tenant TCE entero, como en Outbound (decisión de Chris del
/// 2026-11-16): la vía de Operación Inbound solo les da papel con una operación del Tenant entero. Con una operación que
/// ya no autoriza, ningún perfil tiene acceso total ni cartera, aunque el rol se resolviera un instante antes. Estas pruebas deciden
/// antes de leer la base: el contexto apunta a un servidor que no existe, así que una consulta las haría fallar.
/// </summary>
public class AlcanceConPapelInboundTests
{
    private static readonly Guid TenantTce = Guid.NewGuid();

    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    [InlineData("Consulta")]
    public async Task Con_papel_Inbound_los_perfiles_de_organizacion_alcanzan_el_Tenant_entero_dentro_de_una_peticion_de_Inbound(string rol)
    {
        await using var contexto = ContextoSinServidor();
        var alcance = Alcance(contexto, new Usuario(rol, PapelActivo.Inbound));

        using (AmbitoPeticionInbound.Abrir())
            (await alcance.TieneAccesoTotalAsync()).Should().BeTrue();
    }

    /// <summary>
    /// El rol «Control de acceso» (AF-01) no tiene alcance de cartera ni de Tenant entero con ningún papel, dentro ni fuera de una
    /// petición de Inbound: lo único que abre son los Centros de <c>UsuariosControlAccesoCentro</c>, que lee su propia consulta.
    /// </summary>
    [Theory]
    [InlineData(PapelActivo.Inbound, true)]
    [InlineData(PapelActivo.Inbound, false)]
    [InlineData(PapelActivo.Outbound, false)]
    public async Task El_rol_Control_de_acceso_no_alcanza_ni_cartera_ni_el_Tenant_entero_con_ningun_papel(PapelActivo papel, bool dentroDePeticionInbound)
    {
        await using var contexto = ContextoSinServidor();
        var alcance = Alcance(contexto, new Usuario("ControlAcceso", papel));

        using (dentroDePeticionInbound ? AmbitoPeticionInbound.Abrir() : null)
        {
            (await alcance.TieneAccesoTotalAsync()).Should().BeFalse();
            (await alcance.AlcanzaElTenantEnteroAsync()).Should().BeFalse();
            (await alcance.ObtenerClienteIdsVisiblesAsync()).Should().BeEmpty();
        }
    }

    /// <summary>
    /// Fuera de una petición de Inbound (Trabajadores, Documentos, Empresas… de Outbound), el papel Inbound no da alcance a
    /// ningún perfil: el papel Inbound no abre los lectores de Outbound del Tenant TCE (revisor-puente Opus, ronda 1 de B-03).
    /// </summary>
    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    [InlineData("Consulta")]
    [InlineData("CoordinadorCae")]
    [InlineData("GestorCae")]
    public async Task Con_papel_Inbound_fuera_de_una_peticion_de_Inbound_ningun_perfil_tiene_alcance(string rol)
    {
        await using var contexto = ContextoSinServidor();
        var alcance = Alcance(contexto, new Usuario(rol, PapelActivo.Inbound));

        (await alcance.TieneAccesoTotalAsync()).Should().BeFalse();
        (await alcance.AlcanzaElTenantEnteroAsync()).Should().BeFalse();
        (await alcance.ObtenerClienteIdsVisiblesAsync()).Should().BeEmpty();
    }

    /// <summary>Una misma instancia, dentro y fuera de una petición de Inbound, en los dos órdenes.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Lo_memoizado_dentro_de_una_peticion_de_Inbound_no_vale_fuera_ni_al_reves(bool dentroPrimero)
    {
        await using var contexto = ContextoSinServidor();
        var alcance = Alcance(contexto, new Usuario("Administrador", PapelActivo.Inbound));

        async Task<bool> Dentro()
        {
            using (AmbitoPeticionInbound.Abrir())
                return await alcance.TieneAccesoTotalAsync();
        }

        if (dentroPrimero)
        {
            (await Dentro()).Should().BeTrue();
            (await alcance.TieneAccesoTotalAsync()).Should().BeFalse("fuera no reutiliza el acceso total de dentro");
        }
        else
        {
            (await alcance.TieneAccesoTotalAsync()).Should().BeFalse();
            (await Dentro()).Should().BeTrue("dentro no reutiliza el cero de fuera");
        }
    }

    /// <summary>
    /// Q25, opción B (DECISION_LOG Q25; «Solo Inbound», Chris 2026-11-30): con papel Inbound, dentro de una petición de
    /// Inbound, el Gestor CAE alcanza el Tenant TCE entero por la Asignación de Operación Inbound de su Operador CAE, igual que
    /// el Coordinador CAE, sin Asignación de Cartera y sin acceso total. El contexto no tiene servidor: si el servicio leyera
    /// alguna Asignación de Cartera, la consulta fallaría.
    /// </summary>
    [Theory]
    [InlineData("CoordinadorCae")]
    [InlineData("GestorCae")]
    public async Task Con_papel_Inbound_el_Gestor_CAE_y_el_Coordinador_CAE_por_operacion_alcanzan_el_Tenant_entero_sin_cartera(string rol)
    {
        await using var contexto = ContextoSinServidor();
        var alcance = Alcance(contexto, new Usuario(rol, PapelActivo.Inbound));

        using (AmbitoPeticionInbound.Abrir())
        {
            (await alcance.TieneAccesoTotalAsync()).Should().BeFalse("el Tenant entero es autoridad de Operación, no acceso total");
            (await alcance.AlcanzaElTenantEnteroAsync()).Should().BeTrue();
        }
    }

    /// <summary>
    /// Sin la señal de que entra por la Asignación de Operación (la misma clase que resolvió el rol efectivo), el papel
    /// Inbound no da alcance a ningún perfil de cartera, ni lee cartera para suplirla: fallo cerrado, sin tocar la base.
    /// </summary>
    [Theory]
    [InlineData("CoordinadorCae")]
    [InlineData("GestorCae")]
    [InlineData("Cliente")]
    public async Task Con_papel_Inbound_sin_la_senal_de_operacion_ningun_perfil_de_cartera_tiene_alcance(string rol)
    {
        await using var contexto = ContextoSinServidor();
        var alcance = Alcance(contexto, new Usuario(rol, PapelActivo.Inbound, porOperacion: false));

        using (AmbitoPeticionInbound.Abrir())
        {
            (await alcance.AlcanzaElTenantEnteroAsync()).Should().BeFalse();
            (await alcance.ObtenerClienteIdsVisiblesAsync()).Should().BeEmpty();
        }
    }

    /// <summary>
    /// Revocación (Q25, § 3 del diseño): al cerrar la Asignación de Operación Inbound o vencer la línea Inbound, el papel deja
    /// de ser Inbound (<c>ServicioQueAutorizaLaOperacionAsync</c> ya no la encuentra). La invalidación que
    /// <c>InvalidacionAlcanceBehavior</c> hace antes de cada Command descarta lo memoizado, así que el Gestor CAE no escribe
    /// con el Tenant entero de antes; la lectura de otro circuito la acota la caducidad (<see cref="Sin_alcance_memoizado_caduca_con_la_generacion"/>).
    /// </summary>
    [Fact]
    public async Task Al_dejar_de_autorizar_la_operacion_Inbound_el_Gestor_CAE_pierde_el_Tenant_entero_tras_invalidar()
    {
        await using var contexto = ContextoSinServidor();
        var usuario = new UsuarioInboundRevocable("GestorCae");
        var alcance = Alcance(contexto, usuario);
        var autorizacion = new AutorizacionInbound(usuario);

        using (AmbitoPeticionInbound.Abrir())
        {
            (await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, default)).Should().BeTrue();
            (await alcance.AlcanzaElTenantEnteroAsync()).Should().BeTrue("control: con la operación Inbound vigente");
            usuario.Papel = PapelActivo.OperacionQueYaNoAutoriza;
            alcance.Invalidar();
            (await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, default)).Should().BeFalse();
            (await alcance.AlcanzaElTenantEnteroAsync()).Should().BeFalse();
            (await alcance.ObtenerClienteIdsVisiblesAsync()).Should().BeEmpty();
        }
    }

    [Fact]
    public void La_descripcion_de_Q25_distingue_la_cola_por_defecto_del_ambito_efectivo()
    {
        // Mutación A12: restaurar el comentario que atribuía a la cartera Inbound el límite del Gestor CAE.
        var raiz = AppContext.BaseDirectory;
        while (raiz is not null && !File.Exists(Path.Combine(raiz, "CaeManager.slnx")))
            raiz = Path.GetDirectoryName(raiz);
        raiz.Should().NotBeNull();
        var ruta = Path.Combine(raiz!, "src", "CaeManager.Application", "Inbound", "Autorizacion", "IAutorizacionInbound.cs");
        var descripcion = string.Join(" ", File.ReadLines(ruta)
            .Where(linea => linea.StartsWith("/// ", StringComparison.Ordinal)).Select(linea => linea[4..]));
        descripcion.Should().Contain("Q25").And.Contain("Tenant TCE entero").And.Contain("cola por defecto")
            .And.NotContain("con su cartera Inbound, que acota");
    }

    /// <summary>
    /// Lente de demo Gestor con papel Inbound (Q25, opción B): muestra lo que vería ese Gestor CAE con su cuenta, el Tenant TCE
    /// entero sin cartera, y solo retira el acceso total de la cuenta de demo. No lee ninguna Asignación de Cartera (el
    /// contexto no tiene servidor) y nunca amplía: una cuenta sin alcance sigue sin él con la lente.
    /// </summary>
    [Fact]
    public async Task Con_papel_Inbound_la_lente_Gestor_da_el_Tenant_entero_sin_leer_cartera_y_solo_estrecha()
    {
        await using var contexto = ContextoSinServidor();
        var lente = new LenteGestorFija(Guid.NewGuid());

        var administrador = Alcance(contexto, new Usuario("Administrador", PapelActivo.Inbound), lente: lente);
        using (AmbitoPeticionInbound.Abrir())
        {
            (await administrador.TieneAccesoTotalAsync()).Should().BeFalse("la lente Gestor retira el acceso total");
            (await administrador.AlcanzaElTenantEnteroAsync()).Should().BeTrue();
        }

        var sinAlcance = Alcance(contexto, new Usuario("ControlAcceso", PapelActivo.Inbound), lente: lente);
        using (AmbitoPeticionInbound.Abrir())
            (await sinAlcance.AlcanzaElTenantEnteroAsync()).Should().BeFalse("la lente solo estrecha");
    }

    [Theory]
    [InlineData("Administrador")]
    [InlineData("Consulta")]
    [InlineData("CoordinadorCae")]
    [InlineData("GestorCae")]
    public async Task Una_operacion_que_ya_no_autoriza_no_da_acceso_total_ni_cartera(string rol)
    {
        // El rol se resolvió con la operación todavía vigente; el papel, un instante después, ya no la encuentra.
        await using var contexto = ContextoSinServidor();
        var alcance = Alcance(contexto, new Usuario(rol, PapelActivo.OperacionQueYaNoAutoriza));

        (await alcance.TieneAccesoTotalAsync()).Should().BeFalse();
        (await alcance.AlcanzaElTenantEnteroAsync()).Should().BeFalse();
        (await alcance.ObtenerClienteIdsVisiblesAsync()).Should().BeEmpty();
    }

    /// <summary>
    /// Una misma instancia (un ámbito DI: la petición o el circuito) recorre el Tenant en el fan-out, con papel Outbound, y
    /// lo lee después en el contexto seleccionado, con una operación que ya no autoriza, y al revés: lo memoizado en un lado
    /// no vale en el otro (Codex, ronda 2 de la PR #2293).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Lo_memoizado_en_el_fan_out_no_se_reutiliza_en_el_contexto_seleccionado_ni_al_reves(bool fanOutPrimero)
    {
        await using var contexto = ContextoSinServidor();
        var alcance = Alcance(contexto, new UsuarioConPapelSegunAmbito("Administrador"));

        async Task<bool> EnElFanOut()
        {
            using (AmbitoTenantExplicito.Establecer(TenantTce))
                return await alcance.TieneAccesoTotalAsync();
        }

        if (fanOutPrimero)
        {
            (await EnElFanOut()).Should().BeTrue("control: en el fan-out, Outbound, el Administrador tiene acceso total");
            (await alcance.TieneAccesoTotalAsync()).Should().BeFalse("no reutiliza el acceso total del fan-out");
        }
        else
        {
            (await alcance.TieneAccesoTotalAsync()).Should().BeFalse();
            (await EnElFanOut()).Should().BeTrue("el fan-out no reutiliza el cero del contexto seleccionado");
        }
    }

    /// <summary>
    /// Un «sin alcance» memoizado (una operación que dejó de autorizar un instante) no dura más que la generación: pasada la
    /// caducidad, con la operación de nuevo vigente, el alcance vuelve (Codex, ronda 2 de B-03).
    /// </summary>
    [Fact]
    public async Task Sin_alcance_memoizado_caduca_con_la_generacion()
    {
        await using var contexto = ContextoSinServidor();
        var usuario = new UsuarioConPapelMutable("Administrador", PapelActivo.OperacionQueYaNoAutoriza);
        var reloj = new RelojAvanzable();
        var alcance = new AlcanceDatosService(contexto, usuario, new TenantActualAmbiental { TenantId = TenantTce },
            new SinSesionPrivilegiada(), reloj: reloj);

        (await alcance.TieneAccesoTotalAsync()).Should().BeFalse("control: con la operación que ya no autoriza");
        usuario.Papel = PapelActivo.Outbound;
        (await alcance.TieneAccesoTotalAsync()).Should().BeFalse("dentro de la generación sigue lo memoizado");

        reloj.Avanzar(TimeSpan.FromSeconds(61));
        (await alcance.TieneAccesoTotalAsync()).Should().BeTrue("caducada la generación, el papel se vuelve a leer");
    }
    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    public async Task Control_con_papel_Outbound_el_mismo_perfil_tiene_acceso_total(string rol)
    {
        await using var contexto = ContextoSinServidor();
        var alcance = Alcance(contexto, new Usuario(rol, PapelActivo.Outbound));

        (await alcance.TieneAccesoTotalAsync()).Should().BeTrue();
    }

    /// <summary>
    /// «Inbound sin Outbound» (2026-11-18): al Tenant de origen solo Inbound, dentro de una petición de Outbound, ningún
    /// perfil tiene alcance (no hay <c>ServicioCae.Outbound</c>); fuera de ella (Núcleo) el Administrador TCE conserva el
    /// acceso total. Con <paramref name="soloInbound"/> en falso (Tenant histórico sin líneas o con las dos) no cambia nada.
    /// </summary>
    [Theory]
    [InlineData("Administrador", true)]
    [InlineData("DireccionCae", true)]
    [InlineData("Administrador", false)]
    [InlineData("DireccionCae", false)]
    public async Task Al_Tenant_de_origen_solo_Inbound_una_peticion_de_Outbound_no_le_da_alcance(string rol, bool soloInbound)
    {
        await using var contexto = ContextoSinServidor();
        var alcance = Alcance(contexto, new Usuario(rol, PapelActivo.TenantDeOrigen), Criterio(soloInbound));

        using (AmbitoPeticionOutbound.Fijar(true))
            (await alcance.TieneAccesoTotalAsync()).Should().Be(!soloInbound);
        (await alcance.TieneAccesoTotalAsync()).Should().BeTrue("fuera de una petición de Outbound el Núcleo no cambia");
    }

    /// <summary>
    /// Hallazgo de la segunda opinión sobre la PR #2379: el badge de Visitas de <c>/centros</c> (página del Núcleo) usa
    /// <c>ObtenerProximaVisitaPorCentroQuery</c>, que es de Outbound. Con el alcance real dentro de la petición de Outbound,
    /// al Tenant de origen solo Inbound no le llega ningún Centro y el handler responde vacío sin leer Visitas; al Tenant de
    /// origen con Outbound el alcance no restringe (y el handler lee todas, ver <c>ObtenerProximaVisitaPorCentroAlcanceTests</c>).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Al_Tenant_de_origen_solo_Inbound_el_badge_de_Visitas_no_le_da_ningun_Centro(bool soloInbound)
    {
        await using var contexto = ContextoSinServidor();
        var alcance = Alcance(contexto, new Usuario("Administrador", PapelActivo.TenantDeOrigen), Criterio(soloInbound));
        var handler = new CaeManager.Application.Visitas.Queries.ObtenerProximaVisitaPorCentro
            .ObtenerProximaVisitaPorCentroQueryHandler(new VisitasQueNoSeLeen(), alcance);

        using (AmbitoPeticionOutbound.Fijar(true))
        {
            var centros = await alcance.ObtenerCentroIdsVisiblesAsync();
            if (soloInbound)
            {
                centros.Should().BeEmpty();
                (await handler.Handle(new([Guid.NewGuid()]), CancellationToken.None)).Should().BeEmpty(
                    "sin ningún Centro visible el handler no llega a leer Visitas");
            }
            else
            {
                centros.Should().BeNull("el Tenant de origen con Outbound conserva su alcance sin restricción");
            }
        }
    }

    /// <summary>Unas Visitas que no se pueden leer: si el handler llegara a consultarlas, el test falla.</summary>
    private sealed class VisitasQueNoSeLeen : CaeManager.Application.Visitas.IVisitasQueryContext
    {
        public IQueryable<CaeManager.Domain.Visitas.Visita> Visitas =>
            throw new InvalidOperationException("el handler no debía leer Visitas");
        public IQueryable<CaeManager.Domain.Visitas.VisitaTrabajador> VisitasTrabajadores =>
            throw new InvalidOperationException("el handler no debía leer VisitasTrabajadores");
    }

    private static CriterioDeOutbound Criterio(bool soloInbound) => new(new ServiceCollection()
        .AddSingleton<ITenantActual>(new TenantActualAmbiental { TenantId = TenantTce })
        .AddSingleton<CaeManager.Application.Comercial.LineaOutbound.ITenantSoloInbound>(new SoloInboundFijo(soloInbound))
        .BuildServiceProvider());

    private sealed class SoloInboundFijo(bool soloInbound) : CaeManager.Application.Comercial.LineaOutbound.ITenantSoloInbound
    {
        public Task<bool> EsSoloInboundAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(soloInbound);
    }

    private static AlcanceDatosService Alcance(
        CaeManagerDbContext contexto, ICurrentUserService usuario, ICriterioDeOutbound? criterio = null,
        CaeManager.Application.VistaDemo.IVistaDemoActual? lente = null) =>
        new(contexto, usuario, new TenantActualAmbiental { TenantId = TenantTce }, new SinSesionPrivilegiada(),
            vistaDemo: lente, criterioDeOutbound: criterio);

    /// <summary>Lente de demo Gestor fija sobre un Gestor CAE cualquiera.</summary>
    private sealed class LenteGestorFija(Guid gestorId) : CaeManager.Application.VistaDemo.IVistaDemoActual
    {
        public Task<bool> EstaDisponibleAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<CaeManager.Application.VistaDemo.VistaDemoEfectiva?> ObtenerEfectivaAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<CaeManager.Application.VistaDemo.VistaDemoEfectiva?>(
                new(CaeManager.Application.VistaDemo.VistaDemo.GestorCae, gestorId));
        public Task<IReadOnlyList<CaeManager.Application.VistaDemo.GestorDeVistaDemo>> ObtenerGestoresElegiblesAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CaeManager.Application.VistaDemo.GestorDeVistaDemo>>([]);
        public Task<IReadOnlyList<Guid>?> ObtenerTenantIdsAcotadosAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Guid>?>(null);
    }

    /// <summary>Un Gestor CAE que entra por la Asignación de Operación, con el papel mutable (revocación).</summary>
    private sealed class UsuarioInboundRevocable(string rol) : ICurrentUserService, IEncargoDeAdministracionActual
    {
        public PapelActivo Papel { get; set; } = PapelActivo.Inbound;
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(rol);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>(rol);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(Papel);
        public Task<bool> OperaPorAsignacionDeOperacionAsync() => Task.FromResult(Papel == PapelActivo.Inbound);
        public Task<Guid?> EncargoQueElevaAsync() => Task.FromResult<Guid?>(null);
        public Task<Guid?> EncargoPlenoAsync() => Task.FromResult<Guid?>(null);
        public Guid? EncargoDeLaUltimaResolucion(Guid asignacionOperacionId) => null;
        public bool EncargoPlenoDeLaUltimaResolucion(Guid asignacionOperacionId) => false;
    }

    /// <summary>Un contexto que nunca conecta: el puerto 1 de localhost no tiene ningún PostgreSQL.</summary>
    private static CaeManagerDbContext ContextoSinServidor()
    {
        var tenant = new TenantActualAmbiental { TenantId = TenantTce };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=ninguna;Timeout=1")
            .Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenant);
    }

    /// <summary>Una persona de un Operador CAE externo que entra por la Asignación de Operación de su organización.</summary>
    private sealed class Usuario(string rol, PapelActivo papel, bool porOperacion = true) : ICurrentUserService, IEncargoDeAdministracionActual
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(rol);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>(rol);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
        public Task<bool> OperaPorAsignacionDeOperacionAsync() => Task.FromResult(porOperacion);
        public Task<Guid?> EncargoQueElevaAsync() => Task.FromResult<Guid?>(null);
        public Task<Guid?> EncargoPlenoAsync() => Task.FromResult<Guid?>(null);
        public Guid? EncargoDeLaUltimaResolucion(Guid asignacionOperacionId) => null;
        public bool EncargoPlenoDeLaUltimaResolucion(Guid asignacionOperacionId) => false;
    }

    /// <summary>Papel Outbound en el ámbito explícito del fan-out y, fuera, una operación seleccionada que ya no autoriza.</summary>
    private sealed class UsuarioConPapelSegunAmbito(string rol) : ICurrentUserService, IEncargoDeAdministracionActual
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(rol);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>(rol);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
        public Task<PapelActivo> ObtenerPapelActivoAsync() =>
            Task.FromResult(AmbitoTenantExplicito.TenantIdActual is null ? PapelActivo.OperacionQueYaNoAutoriza : PapelActivo.Outbound);
        public Task<bool> OperaPorAsignacionDeOperacionAsync() => Task.FromResult(true);
        public Task<Guid?> EncargoQueElevaAsync() => Task.FromResult<Guid?>(null);
        public Task<Guid?> EncargoPlenoAsync() => Task.FromResult<Guid?>(null);
        public Guid? EncargoDeLaUltimaResolucion(Guid asignacionOperacionId) => null;
        public bool EncargoPlenoDeLaUltimaResolucion(Guid asignacionOperacionId) => false;
    }

    private sealed class UsuarioConPapelMutable(string rol, PapelActivo papel) : ICurrentUserService
    {
        public PapelActivo Papel { get; set; } = papel;
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(rol);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>(rol);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(Papel);
    }

    /// <summary>Reloj de marcas de tiempo que solo avanza cuando el test lo pide.</summary>
    private sealed class RelojAvanzable : TimeProvider
    {
        private long _marca = 1_000_000;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _marca;
        public void Avanzar(TimeSpan cuanto) => _marca += cuanto.Ticks;
    }
    private sealed class SinSesionPrivilegiada : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);
    }
}
