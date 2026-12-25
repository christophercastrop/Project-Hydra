using CaeManager.Application.Common;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Queries.ObtenerDelegaciones;
using CaeManager.Application.Tests.Comercial;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Operaciones.IncorporacionCartera;
using CaeManager.Application.Usuarios;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Tenants;
using FluentAssertions;

namespace CaeManager.Application.Tests.Tenants;

/// <summary>
/// Hallazgo 16 de la revisiÃ³n 1 a 1 del 2026-10-21: en el contexto de un Tenant beneficiario
/// delegado, <c>/delegaciones</c> enseÃ±aba todas las delegaciones del Operador CAE externo hacia
/// otras Empresas gestionadas. <see cref="ObtenerDelegacionesQuery.TenantAfectadoId"/> estrecha
/// la lista a las que tienen ese Tenant en un extremo, sin soltar nunca el Tenant de origen.
/// </summary>
public class ObtenerDelegacionesQueryTests
{
    private readonly TenantsQueryContextFalso _contexto = new();
    private readonly Tenant _operador = new("Operador CAE externo de prueba", PerfilVocabularioTenant.Consultora);
    private readonly Tenant _beneficiario = new("Empresa gestionada A");
    private readonly Tenant _otraGestionada = new("Empresa gestionada B");
    private readonly Tenant _plataforma = new("Plataforma de prueba", esPlataforma: true);
    private readonly DelegacionTenant _haciaBeneficiario;
    private readonly DelegacionTenant _haciaOtra;
    private readonly DelegacionTenant _soporteAjenoSobreBeneficiario;

    public ObtenerDelegacionesQueryTests()
    {
        _contexto.ListaTenants.AddRange([_operador, _beneficiario, _otraGestionada, _plataforma]);
        _haciaBeneficiario = new DelegacionTenant(_operador.Id, _beneficiario.Id);
        _haciaOtra = new DelegacionTenant(_operador.Id, _otraGestionada.Id);
        // Soporte TALVEG sobre el mismo Tenant beneficiario: no es del Operador CAE externo.
        _soporteAjenoSobreBeneficiario = DelegacionTenant.ParaSoporte(_plataforma.Id, _beneficiario.Id);
        _contexto.ListaDelegacionesTenant.AddRange([_haciaBeneficiario, _haciaOtra, _soporteAjenoSobreBeneficiario]);
    }

    private readonly List<AsignacionOperacion> _operaciones = [];

    private readonly CatalogoIncorporacionCarteraFalso _catalogo = new();
    private readonly DirectorioRolesEnOrigen _identity = new();
    private readonly EquipoFalso _equipo = new();

    private Task<IReadOnlyList<DelegacionDto>> ConsultarAsync(Guid? tenantAfectadoId, Guid? origen = null) =>
        Handler(new Sesion(origen ?? _operador.Id, "Administrador"), null)
            .Handle(new ObtenerDelegacionesQuery(tenantAfectadoId), CancellationToken.None);

    /// <summary>
    /// El handler con la sesión dada. Identity confirma por defecto el rol efectivo de la sesión en su Tenant de
    /// origen (una sesión normal); los tests que van de lo contrario pasan otro <paramref name="rolEnIdentity"/>.
    /// </summary>
    private ObtenerDelegacionesQueryHandler Handler(
        Sesion sesion, CaeManager.Application.Plataforma.IAutorizacionAdminPlataforma? plataforma, string? rolEnIdentity = null)
    {
        if (sesion.Origen is { } origen)
            _identity.Asignar(sesion.Usuario, origen, rolEnIdentity ?? sesion.RolEfectivo);
        return new ObtenerDelegacionesQueryHandler(
            _contexto, sesion, new Operaciones(_operaciones), _identity, _catalogo, _equipo, plataforma);
    }

    private void CarteraViva(Guid usuarioId, Guid propietarioTenantId, Guid? operadorTenantId = null) =>
        _catalogo.CarterasVivas.Add((operadorTenantId ?? _operador.Id, new CarteraVivaDeOperacion(
            Guid.NewGuid(), propietarioTenantId, "Empresa gestionada", usuarioId, "GestorCae", false, null)));

    [Fact]
    public async Task Con_el_Tenant_seleccionado_en_el_extremo_del_Operador_CAE_tambien_sale()
    {
        // Visto desde el Tenant beneficiario: su Operador CAE externo es el otro extremo.
        var delegaciones = await ConsultarAsync(_operador.Id, origen: _beneficiario.Id);

        delegaciones.Select(d => d.Id).Should().Equal([_haciaBeneficiario.Id],
            "la de Soporte TALVEG sobre el mismo Tenant no tiene al Operador CAE externo en ningÃºn extremo");
    }

    [Fact]
    public async Task Marca_la_delegacion_con_operacion_vigente_del_Tenant_entero()
    {
        var ahora = DateTime.UtcNow;
        _operaciones.Add(AsignacionOperacion.Externa(
            _beneficiario.Id, _operador.Id, ServicioCae.Outbound, AmbitoAsignacion.Universal, ahora.AddDays(-1), null, ahora));

        var delegaciones = await ConsultarAsync(null);

        delegaciones.Single(d => d.Id == _haciaBeneficiario.Id).OperacionDelTenantEntero.Should().BeTrue();
        delegaciones.Single(d => d.Id == _haciaOtra.Id).OperacionDelTenantEntero.Should().BeFalse(
            "sin operaciÃ³n sobre esa Empresa gestionada el perfil de origen no es el rol que se ejerce");
    }

    [Fact]
    public async Task Con_un_Tenant_beneficiario_solo_salen_las_delegaciones_que_lo_afectan()
    {
        var delegaciones = await ConsultarAsync(_beneficiario.Id);

        delegaciones.Select(d => d.Id).Should().Equal([_haciaBeneficiario.Id],
            "la delegaciÃ³n hacia otra Empresa gestionada no afecta a este Tenant, y la de Soporte TALVEG no es del Operador CAE externo");
    }

    [Fact]
    public async Task En_la_organizacion_propia_salen_todas_las_del_Tenant_de_origen()
    {
        var delegaciones = await ConsultarAsync(null);

        delegaciones.Select(d => d.Id).Should().BeEquivalentTo([_haciaBeneficiario.Id, _haciaOtra.Id]);
    }

    [Fact]
    public async Task Un_Tenant_sin_relacion_con_el_origen_no_trae_nada()
    {
        // La coordenada de contexto no es autoridad: nombrar el Tenant de plataforma no
        // trae su delegaciÃ³n de soporte, porque el Tenant de origen no participa en ella.
        var delegaciones = await ConsultarAsync(_plataforma.Id);

        delegaciones.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, true, "GestorCae", "Administrador", "Administrador")]
    [InlineData(false, true, "GestorCae", "DireccionCae", "DireccionCae")]
    [InlineData(false, true, "GestorCae", "Consulta", "Consulta")]
    [InlineData(false, false, "GestorCae", "Administrador", "GestorCae")]
    [InlineData(false, false, "CoordinadorCae", "GestorCae", "GestorCae")]
    [InlineData(false, true, "GestorCae", null, "GestorCae")]
    [InlineData(false, true, "GestorCae", "Trabajador", "GestorCae")]
    [InlineData(true, true, "Consulta", "Administrador", "Consulta")]
    [InlineData(true, true, "GestorCae", "Administrador", "Consulta")]
    [InlineData(true, false, "CoordinadorCae", "GestorCae", "Consulta")]
    [InlineData(true, false, "GestorCae", null, "Consulta")]
    public void El_rol_que_se_ensena_es_el_que_ejerce(
        bool esSoporte, bool operacionDelTenantEntero, string rolGuardado, string? rolDeOrigen, string esperado) =>
        TenantsBeneficiariosAutorizados.RolEjercidoEnTenantBeneficiario(esSoporte, operacionDelTenantEntero, rolGuardado, rolDeOrigen)
            .Should().Be(esperado);

    [Fact]
    public async Task En_Soporte_TALVEG_sale_solo_la_persona_de_la_ultima_ventana_y_en_solo_lectura()
    {
        var anterior = new AsignacionOperadorDelegado(_soporteAjenoSobreBeneficiario.Id, Guid.NewGuid(), "GestorCae");
        var ahora = anterior.CreadoEnUtc.AddTicks(1);
        _soporteAjenoSobreBeneficiario.ActivarParaSoporte("Incidencia de prueba", ahora.AddHours(2), ahora);
        while (DateTime.UtcNow < ahora) { }
        var deLaVentana = new AsignacionOperadorDelegado(_soporteAjenoSobreBeneficiario.Id, Guid.NewGuid(), "GestorCae");
        var delOperador = new AsignacionOperadorDelegado(_haciaBeneficiario.Id, Guid.NewGuid(), "GestorCae");
        _contexto.ListaAsignacionesOperadorDelegado.AddRange([anterior, deLaVentana, delOperador]);

        var delegaciones = await ConsultarAsync(null, origen: _beneficiario.Id);

        delegaciones.Single(d => d.EsSoporte).Operadores.Should().Equal(
            new OperadorDelegadoDto(deLaVentana.Id, deLaVentana.UsuarioId, "Consulta"));
        delegaciones.Single(d => d.Id == _haciaBeneficiario.Id).Operadores.Should().Equal(
            [new OperadorDelegadoDto(delOperador.Id, delOperador.UsuarioId, "GestorCae")], "control: fuera de Soporte rige el guardado");
    }

    private sealed class Operaciones(List<AsignacionOperacion> operaciones) : IOperacionesQueryContext
    {
        public IQueryable<AsignacionOperacion> AsignacionesOperacion =>
            new TestAsyncQueryable<AsignacionOperacion>(operaciones.AsQueryable());
        private readonly List<CaeManager.Domain.Tenants.DelegacionTenant> _amparoPorDefecto = [];
        public IQueryable<CaeManager.Domain.Tenants.DelegacionTenant> DelegacionesTenant =>
            CaeManager.Application.Tests.Integraciones.OperacionesEnMemoria.AmparoPorDefecto(operaciones, _amparoPorDefecto);

        public IQueryable<Guid> TenantsSuspendidosIds => new List<Guid>().AsQueryable();
        public IQueryable<AsignacionCartera> AsignacionesCartera =>
            new TestAsyncQueryable<AsignacionCartera>(new List<AsignacionCartera>().AsQueryable());
    }

    private Task<IReadOnlyList<DelegacionDto>> ConsultarComoAsync(
        Guid? origen, string? rolEfectivo, bool conUsuario = true, bool adminPlataforma = false, bool conServicioPlataforma = true,
        Guid? usuario = null, string? perfil = null, string? rolEnIdentity = null) =>
        Handler(new Sesion(origen, rolEfectivo, conUsuario, perfil, usuario),
                conServicioPlataforma ? new PlataformaFalsa(adminPlataforma) : null, rolEnIdentity)
            .Handle(new ObtenerDelegacionesQuery(), CancellationToken.None);

    // ---------- Recorte por Asignación de Cartera (Outbound, DECISION_LOG 2026-11-30) ----------

    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    public async Task Administrador_y_Direccion_CAE_del_Operador_CAE_externo_ven_todas_las_suyas(string rol)
    {
        var delegaciones = await ConsultarComoAsync(_operador.Id, rol);

        delegaciones.Select(d => d.Id).Should().BeEquivalentTo([_haciaBeneficiario.Id, _haciaOtra.Id],
            "alcanzan toda la organizacion sin cartera; la de Soporte TALVEG no es suya");
        delegaciones.Should().OnlyContain(d => d.SomosLaConsultora);
    }

    [Fact]
    public async Task El_Gestor_CAE_ve_solo_las_de_los_Tenants_propietarios_de_su_cartera_viva()
    {
        var gestor = Guid.NewGuid();
        CarteraViva(gestor, _beneficiario.Id);
        // La de otra persona sobre la otra Empresa gestionada, y la suya bajo otro Operador CAE, no cuentan.
        CarteraViva(Guid.NewGuid(), _otraGestionada.Id);
        CarteraViva(gestor, _otraGestionada.Id, operadorTenantId: Guid.NewGuid());

        var delegaciones = await ConsultarComoAsync(_operador.Id, "GestorCae", usuario: gestor);

        delegaciones.Select(d => d.Id).Should().Equal([_haciaBeneficiario.Id]);
    }

    [Fact]
    public async Task El_Gestor_CAE_fuera_de_cartera_no_ve_ninguna()
    {
        var gestor = Guid.NewGuid();
        CarteraViva(Guid.NewGuid(), _beneficiario.Id);

        (await ConsultarComoAsync(_operador.Id, "GestorCae", usuario: gestor)).Should().BeEmpty(
            "en Outbound la Asignacion de Cartera limita la lectura, igual que revocar");
        // Control positivo: con cartera viva propia sobre ese Tenant propietario, la ve.
        CarteraViva(gestor, _beneficiario.Id);
        (await ConsultarComoAsync(_operador.Id, "GestorCae", usuario: gestor)).Should().ContainSingle();
    }

    [Fact]
    public async Task El_Coordinador_CAE_ve_las_de_su_cartera_y_las_de_la_cartera_de_su_equipo_y_no_las_de_otro_equipo()
    {
        var coordinador = Guid.NewGuid();
        var deSuEquipo = Guid.NewGuid();
        var deOtroEquipo = Guid.NewGuid();
        _equipo.Equipos[coordinador] = [deSuEquipo];
        CarteraViva(deSuEquipo, _otraGestionada.Id);
        CarteraViva(deOtroEquipo, _beneficiario.Id);

        var delegaciones = await ConsultarComoAsync(_operador.Id, "CoordinadorCae", usuario: coordinador);

        delegaciones.Select(d => d.Id).Should().Equal([_haciaOtra.Id],
            "conserva el alcance de las carteras de su equipo (AlcanceDatosService, decision del 2026-10-20), nunca el Tenant entero");

        CarteraViva(coordinador, _beneficiario.Id);
        (await ConsultarComoAsync(_operador.Id, "CoordinadorCae", usuario: coordinador)).Select(d => d.Id)
            .Should().BeEquivalentTo([_haciaOtra.Id, _haciaBeneficiario.Id], "su cartera propia tambien cuenta");
    }

    [Fact]
    public async Task El_equipo_de_un_Coordinador_CAE_no_amplia_al_Gestor_CAE()
    {
        var gestor = Guid.NewGuid();
        var otro = Guid.NewGuid();
        _equipo.Equipos[gestor] = [otro]; // aunque el directorio respondiera, solo el Coordinador CAE lo pregunta
        CarteraViva(otro, _beneficiario.Id);

        (await ConsultarComoAsync(_operador.Id, "GestorCae", usuario: gestor)).Should().BeEmpty();
    }

    // Decisión de Chris del 2026-12-01 (opción A, DECISION_LOG de Negocio): del Tenant propietario solo
    // Administrador y Dirección CAE leen lo que su Tenant concede; el resto, fallo cerrado.
    [Theory]
    [InlineData("GestorCae")]
    [InlineData("CoordinadorCae")]
    [InlineData("Consulta")]
    public async Task Desde_el_Tenant_propietario_Gestor_y_Coordinador_CAE_no_ven_las_que_concede(string rol)
    {
        var usuario = Guid.NewGuid();
        // Aun con una cartera viva de su propio Tenant sobre si mismo: lo que su Tenant concede como Tenant propietario
        // no es de su cartera de Operador CAE externo.
        CarteraViva(usuario, _beneficiario.Id, operadorTenantId: _beneficiario.Id);

        (await ConsultarComoAsync(_beneficiario.Id, rol, usuario: usuario)).Should().BeEmpty();
        (await ConsultarComoAsync(_beneficiario.Id, "Administrador")).Should().NotBeEmpty("control positivo del mismo extremo");
    }

    [Fact]
    public async Task El_Tenant_propietario_ve_solo_las_que_le_afectan()
    {
        var delegaciones = await ConsultarComoAsync(_beneficiario.Id, "Administrador");

        delegaciones.Select(d => d.Id).Should().BeEquivalentTo([_haciaBeneficiario.Id, _soporteAjenoSobreBeneficiario.Id],
            "las dos tienen al Tenant propietario como beneficiario; la del Operador CAE hacia otra Empresa gestionada no");
        delegaciones.Should().OnlyContain(d => !d.SomosLaConsultora);
    }

    [Fact]
    public async Task Un_tercero_sin_delegaciones_no_ve_ninguna()
    {
        var tercero = new Tenant("Tenant sin relacion");
        _contexto.ListaTenants.Add(tercero);

        (await ConsultarComoAsync(tercero.Id, "Administrador")).Should().BeEmpty();
    }

    // ---------- Opción B: Tenant operado entero (decisión de Chris del 2026-10-20) ----------

    private void Operacion(Guid propietario, AmbitoAsignacion? ambito = null, Guid? operador = null,
        ServicioCae servicio = ServicioCae.Outbound)
    {
        var ahora = DateTime.UtcNow;
        _operaciones.Add(AsignacionOperacion.Externa(
            propietario, operador ?? _operador.Id, servicio, ambito ?? AmbitoAsignacion.Universal, ahora.AddDays(-1), null, ahora));
    }

    /// <summary>
    /// Coordinador CAE y Consulta (TenantsBeneficiariosAutorizados.RolesConAccesoPorOperacion) leen, sin Asignación de
    /// Cartera, las delegaciones hacia los Tenants propietarios que su organización opera enteros en Outbound. La
    /// operación del Tenant entero de otro Operador CAE sobre la otra Empresa gestionada no la abre.
    /// </summary>
    [Theory]
    [InlineData("CoordinadorCae")]
    [InlineData("Consulta")]
    public async Task Coordinador_CAE_y_Consulta_ven_sin_cartera_las_de_los_Tenants_que_su_organizacion_opera_enteros(string rol)
    {
        (await ConsultarComoAsync(_operador.Id, rol)).Should().BeEmpty("control: sin operacion del Tenant entero, ninguna");

        Operacion(_beneficiario.Id);
        Operacion(_otraGestionada.Id, operador: Guid.NewGuid());

        var delegaciones = await ConsultarComoAsync(_operador.Id, rol);

        delegaciones.Select(d => d.Id).Should().Equal([_haciaBeneficiario.Id]);
        delegaciones.Single().OperacionDelTenantEntero.Should().BeTrue();
    }

    /// <summary>
    /// Condición 1 de Outbound: el Tenant entero solo se abre con una Asignación de Operación del Tenant entero. Ni una
    /// acotada a un Cliente empresarial ni una Inbound del Tenant entero abren la lista a Coordinador CAE o a Consulta.
    /// </summary>
    [Theory]
    [InlineData("CoordinadorCae")]
    [InlineData("Consulta")]
    public async Task Una_operacion_acotada_o_Inbound_no_abre_el_Tenant_entero(string rol)
    {
        Operacion(_beneficiario.Id, AmbitoAsignacion.DeRelacionCliente(Guid.NewGuid()));
        Operacion(_otraGestionada.Id, servicio: ServicioCae.Inbound);

        (await ConsultarComoAsync(_operador.Id, rol)).Should().BeEmpty();

        Operacion(_beneficiario.Id);
        (await ConsultarComoAsync(_operador.Id, rol)).Select(d => d.Id).Should().Equal([_haciaBeneficiario.Id],
            "control positivo: con la del Tenant entero, si");
    }

    /// <summary>
    /// Condición 3 de Outbound: en operaciones acotadas, el Coordinador CAE ve las de su cartera y la de su equipo, nada
    /// más: ni la Empresa gestionada acotada donde solo tiene cartera un Gestor CAE de otro equipo.
    /// </summary>
    [Fact]
    public async Task El_Coordinador_CAE_en_operaciones_acotadas_ve_solo_su_cartera_y_la_de_su_equipo()
    {
        var coordinador = Guid.NewGuid();
        var deSuEquipo = Guid.NewGuid();
        _equipo.Equipos[coordinador] = [deSuEquipo];
        Operacion(_beneficiario.Id, AmbitoAsignacion.DeRelacionCliente(Guid.NewGuid()));
        Operacion(_otraGestionada.Id, AmbitoAsignacion.DeRelacionCliente(Guid.NewGuid()));
        CarteraViva(deSuEquipo, _otraGestionada.Id);
        CarteraViva(Guid.NewGuid(), _beneficiario.Id);

        (await ConsultarComoAsync(_operador.Id, "CoordinadorCae", usuario: coordinador)).Select(d => d.Id)
            .Should().Equal([_haciaOtra.Id]);
    }

    /// <summary>
    /// No se amplía nada al Gestor CAE: aunque su organización opere entero el Tenant propietario, sin cartera viva
    /// propia no ve su delegación; con ella, sí (control positivo).
    /// </summary>
    [Fact]
    public async Task El_Gestor_CAE_no_ve_el_Tenant_operado_entero_sin_cartera_propia()
    {
        var gestor = Guid.NewGuid();
        Operacion(_beneficiario.Id);

        (await ConsultarComoAsync(_operador.Id, "GestorCae", usuario: gestor)).Should().BeEmpty(
            "en Outbound la Asignacion de Cartera limita la autorizacion del Gestor CAE (DECISION_LOG 2026-11-30)");

        CarteraViva(gestor, _beneficiario.Id);
        (await ConsultarComoAsync(_operador.Id, "GestorCae", usuario: gestor)).Select(d => d.Id)
            .Should().Equal([_haciaBeneficiario.Id]);
    }

    /// <summary>
    /// Condición 2 de Outbound: la regla de lectura no da a Consulta ninguna capacidad de escritura. Lee la delegación
    /// del Tenant operado entero, pero «Revocar acceso» (EquipoDelOperadorCaeExterno.PuedeAsync) sigue denegado; el
    /// Administrador del mismo Operador CAE externo, sí (control positivo).
    /// </summary>
    [Fact]
    public async Task Consulta_lee_el_Tenant_operado_entero_pero_no_revoca()
    {
        Operacion(_beneficiario.Id);
        var consulta = new Sesion(_operador.Id, "Consulta");
        var administrador = new Sesion(_operador.Id, "Administrador");
        _identity.Asignar(consulta.Usuario, _operador.Id, "Consulta");
        _identity.Asignar(administrador.Usuario, _operador.Id, "Administrador");
        // Con cartera viva (un Gestor CAE rebajado a Consulta que la conserva): tampoco revoca. Sin ella, admitir a
        // Consulta en PuedeEnLoteAsync por la vía de cartera dejaría este test en verde.
        CarteraViva(consulta.Usuario, _beneficiario.Id);

        (await Handler(consulta, null).Handle(new ObtenerDelegacionesQuery(), CancellationToken.None))
            .Select(d => d.Id).Should().Equal([_haciaBeneficiario.Id]);
        (await EquipoDelOperadorCaeExterno.PuedeAsync(
            _operador.Id, _beneficiario.Id, consulta, _identity, _catalogo, CancellationToken.None)).Should().BeFalse();
        (await EquipoDelOperadorCaeExterno.PuedeAsync(
            _operador.Id, _beneficiario.Id, administrador, _identity, _catalogo, CancellationToken.None)).Should().BeTrue();
    }

    [Theory]
    [InlineData("Cliente")]
    [InlineData("ControlAcceso")]
    [InlineData(null)]
    public async Task Sin_un_rol_con_autoridad_sobre_la_pantalla_no_ve_nada(string? rol)
    {
        // Control: con el mismo origen y un rol que lee, la lista no esta vacia.
        (await ConsultarComoAsync(_operador.Id, "Administrador")).Should().NotBeEmpty();

        (await ConsultarComoAsync(_operador.Id, rol, rolEnIdentity: rol ?? "Consulta")).Should().BeEmpty();
    }

    /// <summary>
    /// Hallazgo bajo 4 de la ronda 1: decide el rol efectivo de la sesión en el Tenant de origen, no el perfil. En una
    /// Sesión Privilegiada de plataforma el rol efectivo es nulo aunque el perfil que decide el alcance sea el del Actor
    /// real; en una sesión limitada a Consulta es Consulta aunque la cuenta sea Administrador. Y la cuenta tiene que
    /// seguir activa con ese rol en Identity.
    /// </summary>
    [Theory]
    [InlineData(null, "Administrador", "Administrador")]      // Sesión Privilegiada: sin rol de negocio
    [InlineData("Consulta", "Administrador", "Administrador")] // sesión limitada a Consulta
    [InlineData("Administrador", "Administrador", "GestorCae")] // Identity ya no le da ese rol
    [InlineData("Administrador", "Administrador", null)]      // cuenta sin rol (o desactivada) en Identity
    public async Task Decide_el_rol_efectivo_confirmado_en_Identity_y_no_el_perfil(
        string? rolEfectivo, string perfil, string? rolEnIdentity)
    {
        (await ConsultarComoAsync(_operador.Id, "Administrador", perfil: "Administrador")).Should().NotBeEmpty(
            "control positivo: sesion normal de Administrador confirmada en Identity");

        var usuario = Guid.NewGuid();
        _identity.Asignar(usuario, _operador.Id, rolEnIdentity);
        var sesion = new Sesion(_operador.Id, rolEfectivo, perfil: perfil, usuario: usuario);
        var handler = new ObtenerDelegacionesQueryHandler(
            _contexto, sesion, new Operaciones(_operaciones), _identity, _catalogo, _equipo, new PlataformaFalsa(false));

        (await handler.Handle(new ObtenerDelegacionesQuery(), CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_usuario_o_sin_Tenant_de_origen_falla_cerrado()
    {
        (await ConsultarComoAsync(_operador.Id, "Administrador", conUsuario: false, adminPlataforma: true)).Should().BeEmpty();
        (await ConsultarComoAsync(null, "Administrador", adminPlataforma: true)).Should().BeEmpty();
    }

    [Fact]
    public async Task La_concesion_AdminPlataforma_global_lee_sin_rol_de_Tenant_y_sin_el_servicio_no()
    {
        var delegaciones = await ConsultarComoAsync(_plataforma.Id, rolEfectivo: null, adminPlataforma: true);
        delegaciones.Select(d => d.Id).Should().Equal([_soporteAjenoSobreBeneficiario.Id],
            "acotada igual al Tenant de origen: la plataforma solo ve las delegaciones en las que participa");

        (await ConsultarComoAsync(_plataforma.Id, rolEfectivo: null, adminPlataforma: false)).Should().BeEmpty();
        (await ConsultarComoAsync(_plataforma.Id, rolEfectivo: null, conServicioPlataforma: false)).Should().BeEmpty(
            "sin el servicio de autorizacion de plataforma la entrada queda cerrada");
    }

    private sealed class PlataformaFalsa(bool global) : CaeManager.Application.Plataforma.IAutorizacionAdminPlataforma
    {
        public Task<bool> PuedeSobreTenantAsync(Guid usuarioId, Guid tenantObjetivoId, CancellationToken cancellationToken = default) =>
            Task.FromResult(global);

        public Task<bool> PuedeGlobalmenteAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
            Task.FromResult(global);
    }

    private sealed class EquipoFalso : IDirectorioEquipoCoordinador
    {
        public Dictionary<Guid, List<Guid>> Equipos { get; } = [];

        public Task<IReadOnlyList<MiembroDeEquipo>> ObtenerEquipoAsync(Guid coordinadorUsuarioId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MiembroDeEquipo>>(Equipos.GetValueOrDefault(coordinadorUsuarioId, [])
                .Select(id => new MiembroDeEquipo(id, $"{id:N}@prueba.test", "Gestor CAE de prueba", true, false))
                .ToList());
    }

    /// <summary>
    /// <paramref name="rolEfectivo"/> es el rol de la sesión en origen (<see cref="ICurrentUserService.ObtenerRolEfectivoAsync"/>);
    /// <paramref name="perfil"/>, el que daría <see cref="ICurrentUserService.ObtenerPerfilQueDecideAlcanceAsync"/>, que por
    /// defecto coincide y que la lectura no debe usar.
    /// </summary>
    private sealed class Sesion(
        Guid? origen, string? rolEfectivo = "Administrador", bool conUsuario = true, string? perfil = null, Guid? usuario = null)
        : ICurrentUserService
    {
        public Guid Usuario { get; } = usuario ?? Guid.NewGuid();
        public Guid? Origen => origen;
        public string? RolEfectivo => rolEfectivo;

        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(conUsuario ? Usuario : null);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult(rolEfectivo);
        public Task<string?> ObtenerPerfilQueDecideAlcanceAsync() => Task.FromResult(perfil ?? rolEfectivo);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult(perfil ?? rolEfectivo);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult(origen);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }
}
