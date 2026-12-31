using CaeManager.Application.CapacidadesTenant;
using CaeManager.Application.Clientes;
using CaeManager.Application.Common;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Operaciones.IncorporacionCartera;
using CaeManager.Application.Usuarios;
using CaeManager.Application.Usuarios.Commands.AsignarCarteraGestorCae;
using CaeManager.Application.Usuarios.Commands.AsignarRolACuenta;
using CaeManager.Application.Usuarios.Commands.CambiarActivacionUsuario;
using CaeManager.Application.Usuarios.Commands.CorregirCorreoCuentaPendiente;
using CaeManager.Application.Usuarios.Commands.CrearUsuario;
using CaeManager.Application.Usuarios.Commands.EditarUsuario;
using CaeManager.Application.Usuarios.Commands.EliminarUsuarioPendiente;
using CaeManager.Application.Usuarios.Commands.GenerarActivacionUsuario;
using CaeManager.Application.Usuarios.Queries.ObtenerCuentaUsuario;
using CaeManager.Application.Usuarios.Queries.ObtenerEmpresasAsignablesEnAlta;
using CaeManager.Domain.Common;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Tenants;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Usuarios;

/// <summary>
/// P1-I2: la autorización de la gestión de cuentas vive en los handlers de
/// <c>Usuarios/Commands</c>, no en la página. Aquí se prueba contra un doble del
/// puerto de Identity que registra si se llegó a escribir: cada denegación tiene
/// que dejar el registro vacío. La frontera de tenant contra PostgreSQL real está
/// en <c>FronteraDeTenantEnGestionDeUsuariosTests</c> (IntegrationTests).
/// </summary>
public partial class GestionCuentasCommandsTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid OtroTenant = Guid.NewGuid();
    private static readonly Guid Actor = Guid.NewGuid();
    private static readonly Guid Cuenta = Guid.NewGuid();

    private static CurrentUserServiceFalso ActorCon(string? rol, Guid? tenantOrigen = null) =>
        new(Actor, rol, tenantOrigen ?? Tenant);

    private static readonly ITenantActual EnSuTenant = new TenantFijo(Tenant);

    // ---------- Quién administra cuentas ----------

    [Theory]
    [InlineData("CoordinadorCae")]
    [InlineData("GestorCae")]
    [InlineData("Consulta")]
    [InlineData("Cliente")]
    [InlineData(null)]
    public async Task Solo_Administrador_y_Direccion_CAE_dan_de_alta_una_cuenta(string? rol)
    {
        var puerto = new GestionCuentasFalsa();

        var resultado = await NuevoAlta(puerto, ActorCon(rol), EnSuTenant)
            .Handle(Alta("GestorCae"), default);

        resultado.Error.Should().Be(AutoridadSobreCuentas.SinAutoridad);
        puerto.Escrituras.Should().BeEmpty();
    }

    [Theory]
    [InlineData("CoordinadorCae")]
    [InlineData("Consulta")]
    [InlineData(null)]
    public async Task Sin_autoridad_no_se_edita_activa_elimina_ni_reenvia_nada(string? rol)
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae", pendiente: true) };
        var actor = ActorCon(rol);

        (await new EditarUsuarioCommandHandler(puerto, actor, EnSuTenant, new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso()).Handle(Edicion("GestorCae"), default))
            .Error.Should().Be(AutoridadSobreCuentas.SinAutoridad);
        (await new CambiarActivacionUsuarioCommandHandler(puerto, actor, EnSuTenant, new CaeManager.Application.Tests.Clientes.TransaccionDeComandoFalsa(), new CaeManager.Application.Tests.Clientes.BloqueoCarteraUsuarioFalso(), new CatalogoIncorporacionCarteraFalso(), new DirectorioDestinosCarteraFalso(null), new DirectorioRolesEnOrigen(), HayOtroAdministrador, new AvisoSinGestorCaeAnotado(), CaeManager.Application.Tests.Comercial.OutboundCerradoTenantTecFijo.Abierto(), new CaeManager.Application.Tests.Operaciones.ResponsabilidadInboundFalsa()).Handle(new(Cuenta, false), default))
            .Error.Should().Be(AutoridadSobreCuentas.SinAutoridad);
        (await new EliminarUsuarioPendienteCommandHandler(puerto, actor, EnSuTenant, new TransaccionDeComandoFalsa(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso()).Handle(new(Cuenta, VersionLeida), default))
            .Error.Should().Be(AutoridadSobreCuentas.SinAutoridad);
        (await new GenerarActivacionUsuarioCommandHandler(puerto, actor, EnSuTenant).Handle(new(Cuenta), default))
            .Error.Should().Be(AutoridadSobreCuentas.SinAutoridad);
        (await new ObtenerCuentaUsuarioQueryHandler(puerto, actor).Handle(new(Cuenta), default))
            .Error.Should().Be(AutoridadSobreCuentas.SinAutoridad);

        puerto.Escrituras.Should().BeEmpty();
    }

    [Theory]
    [InlineData("DireccionCae")]
    [InlineData("GestorCae")]
    public async Task Solo_un_Administrador_asigna_rol_a_una_cuenta_pendiente(string rol)
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia(null) };

        var resultado = await new AsignarRolACuentaCommandHandler(puerto, ActorCon(rol), EnSuTenant, new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso())
            .Handle(new AsignarRolACuentaCommand(Cuenta, "Consulta", VersionLeida), default);

        resultado.Error.Should().Be(AutoridadSobreCuentas.SinAutoridad);
        puerto.Escrituras.Should().BeEmpty();
    }

    // ---------- Alta ----------

    [Fact]
    public async Task El_alta_nace_en_el_Context_Workspace_activo_con_su_rol_y_un_token_de_activacion()
    {
        var puerto = new GestionCuentasFalsa();

        var resultado = await NuevoAlta(puerto, ActorCon("DireccionCae"), EnSuTenant)
            .Handle(Alta("Consulta"), default);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : "");
        puerto.Creadas.Should().ContainSingle().Which.TenantId.Should().Be(Tenant);
        puerto.Escrituras.Should().Equal($"crear:{resultado.Valor.UsuarioId}", $"rol:{resultado.Valor.UsuarioId}:Consulta");
        resultado.Valor.TokenActivacion.Should().Be("token");
        resultado.Valor.FalloAlAsignarRol.Should().BeNull();
    }

    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    public async Task Un_rol_reservado_no_se_da_de_alta_desde_un_Context_Workspace_ajeno(string rol)
    {
        var puerto = new GestionCuentasFalsa();

        var resultado = await NuevoAlta(puerto, ActorCon("Administrador", OtroTenant), EnSuTenant)
            .Handle(Alta(rol), default);

        resultado.Error.Codigo.Should().Be("Usuarios.RolReservadoAlTenantDeOrigen");
        puerto.Escrituras.Should().BeEmpty();
    }

    // ---------- Quién concede Administrador (decisión del 2026-10-30) ----------

    // Coordinador CAE y Gestor CAE ni siquiera gestionan cuentas (los para SinAutoridad, ver
    // arriba); Dirección CAE es el único rol que pasa esa puerta y se para en la regla nueva.
    [Fact]
    public async Task Direccion_CAE_no_da_de_alta_una_cuenta_Administrador()
    {
        var puerto = new GestionCuentasFalsa();

        var resultado = await NuevoAlta(puerto, ActorCon("DireccionCae"), EnSuTenant)
            .Handle(Alta("Administrador"), default);

        resultado.Error.Should().Be(AutoridadSobreCuentas.SoloUnAdministradorConcedeAdministrador);
        puerto.Escrituras.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_Administrador_da_de_alta_a_otro_Administrador_en_su_Tenant()
    {
        var puerto = new GestionCuentasFalsa();

        var resultado = await NuevoAlta(puerto, ActorCon("Administrador"), EnSuTenant)
            .Handle(Alta("Administrador"), default);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : "");
        puerto.Escrituras.Should().Equal($"crear:{resultado.Valor.UsuarioId}", $"rol:{resultado.Valor.UsuarioId}:Administrador");
    }

    [Fact]
    public async Task Direccion_CAE_sigue_dando_de_alta_cuentas_Direccion_CAE()
    {
        var puerto = new GestionCuentasFalsa();

        var resultado = await NuevoAlta(puerto, ActorCon("DireccionCae"), EnSuTenant)
            .Handle(Alta("DireccionCae"), default);

        resultado.EsExitoso.Should().BeTrue("la regla del 2026-10-30 solo reserva Administrador");
    }

    [Fact]
    public async Task Direccion_CAE_no_promociona_a_otra_cuenta_a_Administrador()
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae") };

        var resultado = await new EditarUsuarioCommandHandler(puerto, ActorCon("DireccionCae"), EnSuTenant, new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso())
            .Handle(Edicion("Administrador"), default);

        resultado.Error.Should().Be(AutoridadSobreCuentas.SoloUnAdministradorConcedeAdministrador);
        puerto.Escrituras.Should().BeEmpty("se decide antes de escribir nada, tampoco el nombre");
    }

    [Fact]
    public async Task Direccion_CAE_no_se_concede_Administrador_a_si_misma()
    {
        var puerto = new GestionCuentasFalsa { [Actor] = CuentaPropia("DireccionCae", id: Actor) };

        var resultado = await new EditarUsuarioCommandHandler(puerto, ActorCon("DireccionCae"), EnSuTenant, new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso())
            .Handle(new EditarUsuarioCommand(Actor, "Yo", "Administrador", null, null, false, VersionLeida), default);

        resultado.Error.Should().Be(AutoridadSobreCuentas.SoloUnAdministradorConcedeAdministrador);
        puerto.Escrituras.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_Administrador_promociona_a_otra_cuenta_a_Administrador()
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae") };

        var resultado = await new EditarUsuarioCommandHandler(puerto, ActorCon("Administrador"), EnSuTenant, new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso())
            .Handle(Edicion("Administrador"), default);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : "");
        puerto.CambiosDeRol.Should().ContainSingle();
    }

    [Fact]
    public async Task Sin_rol_efectivo_no_se_concede_Administrador_aunque_el_puerto_lo_permitiera()
    {
        // Sesión Privilegiada de Soporte TALVEG: sin rol de negocio. Su camino para sembrar
        // un Administrador es el alta del Tenant, no /usuarios.
        (await AutoridadSobreCuentas.VerificarConcesionDeAdministradorAsync("Administrador", ActorCon(null)))
            .Error.Should().Be(AutoridadSobreCuentas.SoloUnAdministradorConcedeAdministrador);
        (await AutoridadSobreCuentas.VerificarConcesionDeAdministradorAsync("GestorCae", ActorCon(null)))
            .EsExitoso.Should().BeTrue();
    }

    [Theory]
    [InlineData("Administrador", "Administrador", true)]
    [InlineData("Administrador", "GestorCae", false)]
    public async Task El_permiso_sensible_solo_lo_concede_un_Administrador_a_otro_Administrador(
        string rolActor, string rolNuevo, bool esperado)
    {
        var puerto = new GestionCuentasFalsa();

        await NuevoAlta(puerto, ActorCon(rolActor), EnSuTenant)
            .Handle(Alta(rolNuevo, permiso: true), default);

        puerto.Creadas.Should().ContainSingle().Which.PermisoConsultarAccesoDocumentosSensibles.Should().Be(esperado);
    }

    [Fact]
    public async Task Una_cuenta_Cliente_sin_empresa_vinculada_no_se_da_de_alta()
    {
        var puerto = new GestionCuentasFalsa();

        var resultado = await NuevoAlta(puerto, ActorCon("Administrador"), EnSuTenant)
            .Handle(Alta("Cliente"), default);

        resultado.Error.Should().Be(AutoridadSobreCuentas.ClienteRequerido);
        puerto.Escrituras.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_rol_que_no_existe_no_se_da_de_alta()
    {
        var puerto = new GestionCuentasFalsa();

        var resultado = await NuevoAlta(puerto, ActorCon("Administrador"), EnSuTenant)
            .Handle(Alta("SuperAdmin"), default);

        resultado.Error.Should().Be(AutoridadSobreCuentas.RolDesconocido);
        puerto.Escrituras.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("SuperAdmin")]
    public async Task Asignar_rol_rechaza_un_rol_vacio_o_desconocido_sin_leer_ni_escribir(string? rol)
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia(null) };

        var resultado = await new AsignarRolACuentaCommandHandler(
                puerto, ActorCon("Administrador"), EnSuTenant, new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso())
            .Handle(new AsignarRolACuentaCommand(Cuenta, rol!, VersionLeida), default);

        resultado.Error.Should().Be(AutoridadSobreCuentas.RolDesconocido);
        puerto.Lecturas.Should().BeEmpty();
        puerto.Escrituras.Should().BeEmpty();
    }

    // ---------- Propiedad, no visibilidad ----------

    [Fact]
    public async Task La_cuenta_de_otra_organizacion_no_se_edita_activa_elimina_ni_reenvia()
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae", pendiente: true) with { EsPropiaDelTenantActual = false } };
        var actor = ActorCon("Administrador");

        (await new EditarUsuarioCommandHandler(puerto, actor, EnSuTenant, new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso()).Handle(Edicion("GestorCae"), default))
            .Error.Should().Be(AutoridadSobreCuentas.NoEncontrado);
        (await new CambiarActivacionUsuarioCommandHandler(puerto, actor, EnSuTenant, new CaeManager.Application.Tests.Clientes.TransaccionDeComandoFalsa(), new CaeManager.Application.Tests.Clientes.BloqueoCarteraUsuarioFalso(), new CatalogoIncorporacionCarteraFalso(), new DirectorioDestinosCarteraFalso(null), new DirectorioRolesEnOrigen(), HayOtroAdministrador, new AvisoSinGestorCaeAnotado(), CaeManager.Application.Tests.Comercial.OutboundCerradoTenantTecFijo.Abierto(), new CaeManager.Application.Tests.Operaciones.ResponsabilidadInboundFalsa()).Handle(new(Cuenta, false), default))
            .Error.Should().Be(AutoridadSobreCuentas.NoEncontrado);
        (await new EliminarUsuarioPendienteCommandHandler(puerto, actor, EnSuTenant, new TransaccionDeComandoFalsa(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso()).Handle(new(Cuenta, VersionLeida), default))
            .Error.Should().Be(AutoridadSobreCuentas.NoEncontrado);
        (await new GenerarActivacionUsuarioCommandHandler(puerto, actor, EnSuTenant).Handle(new(Cuenta), default))
            .Error.Should().Be(AutoridadSobreCuentas.NoEncontrado);
        (await new ObtenerCuentaUsuarioQueryHandler(puerto, actor).Handle(new(Cuenta), default))
            .Error.Should().Be(AutoridadSobreCuentas.NoEncontrado);

        puerto.Escrituras.Should().BeEmpty();
    }

    [Fact]
    public async Task Asignar_rol_pregunta_por_la_propiedad_antes_de_leer_la_cuenta()
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia(null) with { EsPropiaDelTenantActual = false } };

        var resultado = await new AsignarRolACuentaCommandHandler(puerto, ActorCon("Administrador"), EnSuTenant, new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso())
            .Handle(new AsignarRolACuentaCommand(Cuenta, "Consulta", VersionLeida), default);

        resultado.Error.Should().Be(AutoridadSobreCuentas.NoEncontrado);
        puerto.Lecturas.Should().BeEmpty("sin ser propia ni siquiera se lee la cuenta");
        puerto.Escrituras.Should().BeEmpty();
    }

    [Fact]
    public async Task No_se_asigna_un_segundo_rol_a_una_cuenta_que_ya_tiene_uno()
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae") };

        var resultado = await new AsignarRolACuentaCommandHandler(puerto, ActorCon("Administrador"), EnSuTenant, new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso())
            .Handle(new AsignarRolACuentaCommand(Cuenta, "Consulta", VersionLeida), default);

        resultado.Error.Should().Be(AsignarRolACuentaCommandHandler.CuentaConRol,
            "AddToRoleAsync añade sin quitar: la invariante es un rol por cuenta");
        puerto.Escrituras.Should().BeEmpty();
    }

    // ---------- Edición ----------

    [Fact]
    public async Task Un_Administrador_no_se_concede_a_si_mismo_el_permiso_sensible()
    {
        var puerto = new GestionCuentasFalsa { [Actor] = CuentaPropia("Administrador", id: Actor) };

        var resultado = await new EditarUsuarioCommandHandler(puerto, ActorCon("Administrador"), EnSuTenant, new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso())
            .Handle(new EditarUsuarioCommand(Actor, "Yo", "Administrador", null, null, true, VersionLeida), default);

        resultado.Error.Should().Be(EditarUsuarioCommandHandler.AutogestionPermisoSensible);
        puerto.Escrituras.Should().BeEmpty();
    }

    [Fact]
    public async Task Direccion_CAE_que_intenta_promover_a_Administrador_no_toca_un_permiso_sensible_antiguo()
    {
        // Hasta la decisión del 2026-10-30 la promoción pasaba y el permiso nacía en false. Ahora
        // la promoción misma se rechaza antes de escribir: ni rol ni permiso.
        var puerto = new GestionCuentasFalsa
        {
            [Cuenta] = CuentaPropia("GestorCae") with { PermisoConsultarAccesoDocumentosSensibles = true },
        };

        var resultado = await new EditarUsuarioCommandHandler(puerto, ActorCon("DireccionCae"), EnSuTenant, new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso())
            .Handle(Edicion("Administrador", permiso: true), default);

        resultado.Error.Should().Be(AutoridadSobreCuentas.SoloUnAdministradorConcedeAdministrador);
        puerto.Datos.Should().BeEmpty();
        puerto.CambiosDeRol.Should().BeEmpty();
    }

    [Fact]
    public async Task Direccion_CAE_editando_a_un_Administrador_conserva_su_permiso_sensible()
    {
        var puerto = new GestionCuentasFalsa
        {
            [Cuenta] = CuentaPropia("Administrador") with { PermisoConsultarAccesoDocumentosSensibles = true },
        };

        await new EditarUsuarioCommandHandler(puerto, ActorCon("DireccionCae"), EnSuTenant, new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso())
            .Handle(Edicion("Administrador", permiso: false), default);

        puerto.Datos.Should().ContainSingle().Which.PermisoConsultarAccesoDocumentosSensibles.Should().BeTrue();
        puerto.CambiosDeRol.Should().BeEmpty("conservar el rol no es concederlo");
    }

    [Fact]
    public async Task Editar_una_cuenta_con_rol_reservado_desde_un_Context_Workspace_ajeno_ya_no_se_permite_ni_conservando_el_rol()
    {
        // Hasta la decisión D-8 (2026-10-08) esto pasaba: «conservar no es conceder». La regla sobre el
        // destino lo cierra: desde fuera de su Tenant de origen nadie gestiona una cuenta de Propiedad.
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("Administrador") };

        var resultado = await new EditarUsuarioCommandHandler(puerto, ActorCon("Administrador", OtroTenant), EnSuTenant, new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso())
            .Handle(Edicion("Administrador"), default);

        resultado.Error.Should().Be(CuentasConRolDePropiedad.SoloElTenantPropietario);
        puerto.Escrituras.Should().BeEmpty();
    }

    [Fact]
    public async Task Conceder_un_rol_reservado_desde_un_Context_Workspace_ajeno_no_escribe_nada()
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae") };

        var resultado = await new EditarUsuarioCommandHandler(puerto, ActorCon("Administrador", OtroTenant), EnSuTenant, new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso())
            .Handle(Edicion("DireccionCae"), default);

        resultado.Error.Codigo.Should().Be("Usuarios.RolReservadoAlTenantDeOrigen");
        puerto.Escrituras.Should().BeEmpty();
    }

    // ---------- Activación, baja y reenvío ----------

    [Fact]
    public async Task Nadie_desactiva_ni_elimina_su_propia_cuenta()
    {
        var puerto = new GestionCuentasFalsa { [Actor] = CuentaPropia("Administrador", pendiente: true, id: Actor) };
        var actor = ActorCon("Administrador");

        (await new CambiarActivacionUsuarioCommandHandler(puerto, actor, EnSuTenant, new CaeManager.Application.Tests.Clientes.TransaccionDeComandoFalsa(), new CaeManager.Application.Tests.Clientes.BloqueoCarteraUsuarioFalso(), new CatalogoIncorporacionCarteraFalso(), new DirectorioDestinosCarteraFalso(null), new DirectorioRolesEnOrigen(), HayOtroAdministrador, new AvisoSinGestorCaeAnotado(), CaeManager.Application.Tests.Comercial.OutboundCerradoTenantTecFijo.Abierto(), new CaeManager.Application.Tests.Operaciones.ResponsabilidadInboundFalsa()).Handle(new(Actor, false), default))
            .Error.Codigo.Should().Be("Usuarios.PropiaCuenta");
        (await new EliminarUsuarioPendienteCommandHandler(puerto, actor, EnSuTenant, new TransaccionDeComandoFalsa(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso()).Handle(new(Actor, VersionLeida), default))
            .Error.Codigo.Should().Be("Usuarios.PropiaCuenta");

        puerto.Escrituras.Should().BeEmpty();
    }

    /// <summary>
    /// Revisión Codex de FS-25 (ronda 2): desactivar toma el candado exclusivo de cartera de
    /// la cuenta dentro de una transacción; reactivar no lo necesita.
    /// </summary>
    [Fact]
    public async Task Desactivar_toma_el_candado_exclusivo_de_cartera_dentro_de_una_transaccion()
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae") };
        var transaccion = new CaeManager.Application.Tests.Clientes.TransaccionDeComandoFalsa();
        var bloqueo = new CaeManager.Application.Tests.Clientes.BloqueoCarteraUsuarioFalso();
        var handler = new CambiarActivacionUsuarioCommandHandler(puerto, ActorCon("Administrador"), EnSuTenant, transaccion, bloqueo, new CatalogoIncorporacionCarteraFalso(), new DirectorioDestinosCarteraFalso(null), new DirectorioRolesEnOrigen(), HayOtroAdministrador, new AvisoSinGestorCaeAnotado(), CaeManager.Application.Tests.Comercial.OutboundCerradoTenantTecFijo.Abierto(), new CaeManager.Application.Tests.Operaciones.ResponsabilidadInboundFalsa());

        (await handler.Handle(new(Cuenta, false), default)).EsExitoso.Should().BeTrue();
        (await handler.Handle(new(Cuenta, true), default)).EsExitoso.Should().BeTrue();

        bloqueo.Exclusivos.Should().Equal(Cuenta);
        transaccion.Confirmadas.Should().Be(2);
        puerto.Escrituras.Should().Equal($"activacion:{Cuenta}:False", $"activacion:{Cuenta}:True");
    }

    // ---------- Relevo del principal al desactivar (ADR-011 § 2.7, enmienda 2026-10-08) ----------

    private static readonly Guid Propietario = Guid.NewGuid();
    private static readonly Guid OperacionExterna = Guid.NewGuid();
    private static readonly Guid Coordinador = Guid.NewGuid();
    private static readonly Guid Apoyo = Guid.NewGuid();

    private readonly CaeManager.Application.Tests.Clientes.BloqueoCarteraUsuarioFalso _bloqueoDelRelevo = new();

    /// <summary>
    /// <see cref="Cuenta"/> es un Coordinador CAE principal de una operación externa. Desde la decisión del
    /// 2026-11-14 solo la cartera de un Gestor CAE se retira al desactivarlo (ver los tests de más abajo);
    /// un Coordinador CAE conserva la suya y solo pierde la marca, que sigue el relevo de ADR-011 § 2.7.
    /// </summary>
    private (CambiarActivacionUsuarioCommandHandler Handler, CatalogoIncorporacionCarteraFalso Catalogo, CaeManager.Application.Tests.Clientes.TransaccionDeComandoFalsa Transaccion)
        DesactivacionDelPrincipal(Guid? coordinador, bool coordinadorActivo = true,
            CaeManager.Application.Tests.Comercial.OutboundCerradoTenantTecFijo? outbound = null)
    {
        var catalogo = new CatalogoIncorporacionCarteraFalso();
        catalogo.CarterasVivas.Add((Tenant, new CarteraVivaDeOperacion(OperacionExterna, Propietario, "Talleres Norte", Cuenta, "CoordinadorCae", true, null)));
        catalogo.CarterasVivas.Add((Tenant, new CarteraVivaDeOperacion(OperacionExterna, Propietario, "Talleres Norte", Apoyo, "GestorCae", false, null)));
        var roles = new DirectorioRolesEnOrigen();
        roles.Asignar(Coordinador, Tenant, "CoordinadorCae");
        if (!coordinadorActivo) roles.Desactivar(Coordinador);
        var transaccion = new CaeManager.Application.Tests.Clientes.TransaccionDeComandoFalsa();
        var handler = new CambiarActivacionUsuarioCommandHandler(
            new GestionCuentasFalsa { [Cuenta] = CuentaPropia("CoordinadorCae") }, ActorCon("Administrador"), EnSuTenant, transaccion,
            _bloqueoDelRelevo, catalogo,
            new DirectorioDestinosCarteraFalso(new DestinoCartera(false, "GestorCae", coordinador, EsOperadorDelegado: false)), roles, HayOtroAdministrador, new AvisoSinGestorCaeAnotado(), outbound ?? CaeManager.Application.Tests.Comercial.OutboundCerradoTenantTecFijo.Abierto(), new CaeManager.Application.Tests.Operaciones.ResponsabilidadInboundFalsa());
        return (handler, catalogo, transaccion);
    }

    /// <summary>
    /// D3 (DECISION_LOG 2026-11-19 punto 2 y 2026-11-20 punto 6): el relevo como consecuencia de una baja sigue permitido
    /// con el Tenant beneficiario cerrado, con el Tenant de origen del Operador CAE externo cerrado o con los dos, también
    /// cuando emite una Asignación de Cartera nueva (al Coordinador CAE propio o, sin él, por escalado). Es la otra cara de
    /// R1: lo que se deniega es asumir sin baja previa (<c>PrincipalSinRelevoTests</c>).
    /// </summary>
    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    public async Task D3_el_relevo_del_principal_por_su_baja_sigue_permitido_con_Outbound_cerrado(
        bool beneficiarioCerrado, bool operadorCerrado, bool conCoordinadorPropio)
    {
        var outbound = new CaeManager.Application.Tests.Comercial.OutboundCerradoTenantTecFijo(
            t => (beneficiarioCerrado && t == Propietario) || (operadorCerrado && t == Tenant));
        var (handler, catalogo, transaccion) = DesactivacionDelPrincipal(conCoordinadorPropio ? Coordinador : null, outbound: outbound);

        (await handler.Handle(new(Cuenta, false), default)).EsExitoso.Should().BeTrue();

        PrincipalDe(catalogo).Should().Be(Coordinador, "el relevo sustituye al principal que se va y no amplía");
        catalogo.CarterasVivas.Single(c => c.Cartera.UsuarioId == Coordinador).Cartera.Rol.Should().Be("CoordinadorCae");
        transaccion.Confirmadas.Should().Be(1);
    }

    /// <summary>
    /// D3, R1 (DECISION_LOG 2026-11-20, punto 5): al reactivar, la cuenta que pasa a ser la única elegible no
    /// asume las operaciones sin principal si Outbound está cerrado para su Tenant beneficiario o para el Tenant de origen
    /// del Operador CAE: no hay baja previa que lo justifique. La reactivación se confirma igual.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task D3_reactivar_al_unico_elegible_no_asume_las_operaciones_sin_principal_con_Outbound_cerrado(
        bool beneficiarioCerrado, bool operadorCerrado)
    {
        var catalogo = new CatalogoIncorporacionCarteraFalso();
        catalogo.Asignables.Add((Tenant, new TenantCandidatoIncorporacion(Propietario, "Talleres Norte", OperacionExterna)));
        var roles = new DirectorioRolesEnOrigen();
        roles.Asignar(Cuenta, Tenant, "CoordinadorCae");
        var outbound = new CaeManager.Application.Tests.Comercial.OutboundCerradoTenantTecFijo(
            t => (beneficiarioCerrado && t == Propietario) || (operadorCerrado && t == Tenant));
        var transaccion = new CaeManager.Application.Tests.Clientes.TransaccionDeComandoFalsa();
        var handler = new CambiarActivacionUsuarioCommandHandler(
            new GestionCuentasFalsa { [Cuenta] = CuentaPropia("CoordinadorCae") }, ActorCon("Administrador"), EnSuTenant, transaccion,
            _bloqueoDelRelevo, catalogo, new DirectorioDestinosCarteraFalso(null), roles, HayOtroAdministrador,
            new AvisoSinGestorCaeAnotado(), outbound, new CaeManager.Application.Tests.Operaciones.ResponsabilidadInboundFalsa());

        (await handler.Handle(new(Cuenta, true), default)).EsExitoso.Should().BeTrue();

        PrincipalDe(catalogo).Should().Be(beneficiarioCerrado || operadorCerrado ? null : Cuenta,
            "con los dos abiertos la única cuenta elegible recibe la operación sin principal; con uno cerrado, no");
        transaccion.Confirmadas.Should().Be(1);
    }

    private static Guid? PrincipalDe(CatalogoIncorporacionCarteraFalso catalogo) =>
        catalogo.CarterasVivas.Where(c => c.Cartera.EsPrincipal).Select(c => (Guid?)c.Cartera.UsuarioId).SingleOrDefault();

    [Fact]
    public async Task Desactivar_a_un_Coordinador_CAE_principal_pasa_la_marca_a_su_Coordinador_CAE_y_conserva_su_cartera()
    {
        var (handler, catalogo, transaccion) = DesactivacionDelPrincipal(Coordinador);

        (await handler.Handle(new(Cuenta, false), default)).EsExitoso.Should().BeTrue();

        PrincipalDe(catalogo).Should().Be(Coordinador);
        catalogo.CarterasVivas.Single(c => c.Cartera.UsuarioId == Coordinador).Cartera.Rol.Should().Be("CoordinadorCae");
        catalogo.CarterasVivas.Select(c => c.Cartera.UsuarioId).Should().BeEquivalentTo(
            [Cuenta, Apoyo, Coordinador],
            "un Coordinador CAE desactivado pierde la marca y conserva su cartera: la decisión del 2026-11-14 retira solo la del Gestor CAE; el apoyo no se toca");
        catalogo.Retiradas.Should().BeEmpty();
        // Apagar y relevar van con el Tenant propietario como ámbito, cada uno con su guardado.
        catalogo.CambiosDeMarca.Select(c => (c.Paso, c.TenantActivo)).Should().Equal(
            ("apagar", Propietario), ("guardar", Propietario), ("relevar", Propietario), ("guardar", Propietario));
        transaccion.Confirmadas.Should().Be(1);
        _bloqueoDelRelevo.Exclusivos.Should().Equal(Cuenta);
        _bloqueoDelRelevo.Compartidos.Should().Equal([Coordinador], "quien recibe la marca no puede estar desactivándose a la vez");
    }

    [Fact]
    public async Task Desactivar_al_principal_cuyo_Coordinador_CAE_esta_desactivado_y_sin_nadie_mas_deja_la_operacion_sin_principal()
    {
        var (handler, catalogo, _) = DesactivacionDelPrincipal(Coordinador, coordinadorActivo: false);

        (await handler.Handle(new(Cuenta, false), default)).EsExitoso.Should().BeTrue();

        PrincipalDe(catalogo).Should().BeNull();
        catalogo.CarterasVivas.Select(c => c.Cartera.UsuarioId).Should().BeEquivalentTo([Cuenta, Apoyo]);
        catalogo.CambiosDeMarca.Select(c => c.Paso).Should().Equal("apagar", "guardar");
    }

    [Fact]
    public async Task Desactivar_al_principal_sin_Coordinador_CAE_propio_escala_al_unico_Coordinador_CAE_del_Operador_CAE()
    {
        var (handler, catalogo, transaccion) = DesactivacionDelPrincipal(coordinador: null);

        (await handler.Handle(new(Cuenta, false), default)).EsExitoso.Should().BeTrue();

        PrincipalDe(catalogo).Should().Be(Coordinador, "D-7: sin a quién relevar, el único del primer perfil con alguien recibe la cartera principal");
        catalogo.CarterasVivas.Single(c => c.Cartera.UsuarioId == Coordinador).Cartera.Rol.Should().Be("CoordinadorCae");
        transaccion.Confirmadas.Should().Be(1, "en la misma transacción de la desactivación");
        _bloqueoDelRelevo.Compartidos.Should().Equal([Coordinador], "quien recibe la marca no puede estar desactivándose a la vez");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sin_saber_si_la_activacion_se_guardo_no_afirma_que_fallara(bool activar)
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae") };
        var handler = new CambiarActivacionUsuarioCommandHandler(puerto, ActorCon("Administrador"), EnSuTenant,
            new TransaccionIncierta(), new CaeManager.Application.Tests.Clientes.BloqueoCarteraUsuarioFalso(),
            new CatalogoIncorporacionCarteraFalso(), new DirectorioDestinosCarteraFalso(null), new DirectorioRolesEnOrigen(),
            HayOtroAdministrador, new AvisoSinGestorCaeAnotado(), CaeManager.Application.Tests.Comercial.OutboundCerradoTenantTecFijo.Abierto(),
            new CaeManager.Application.Tests.Operaciones.ResponsabilidadInboundFalsa());

        DebePedirQueSeCompruebe((await handler.Handle(new(Cuenta, activar), default)).Error);
    }

    [Fact]
    public async Task Editar_sin_saber_si_se_guardo_pide_comprobarlo_en_vez_de_lanzar()
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae") };
        var handler = new EditarUsuarioCommandHandler(puerto, ActorCon("Administrador"), EnSuTenant, new TransaccionIncierta(),
            new AsignacionAutomaticaInerte(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso());

        DebePedirQueSeCompruebe((await handler.Handle(Edicion("GestorCae"), default)).Error);
    }

    // Error se compara solo por el código, y lo que se lee en pantalla es el mensaje.
    private static void DebePedirQueSeCompruebe(Error error)
    {
        error.Should().Be(ConcesionConRecuperacion.ConfirmacionIncierta);
        error.Mensaje.Should().Be(ConcesionConRecuperacion.ConfirmacionIncierta.Mensaje);
    }

    [Fact]
    public async Task Reactivar_no_devuelve_ni_mueve_la_marca()
    {
        var (handler, catalogo, _) = DesactivacionDelPrincipal(Coordinador);

        (await handler.Handle(new(Cuenta, true), default)).EsExitoso.Should().BeTrue();

        PrincipalDe(catalogo).Should().Be(Cuenta);
        catalogo.CambiosDeMarca.Should().BeEmpty();
    }

    [Fact]
    public async Task Desactivar_a_quien_solo_tiene_cartera_de_apoyo_no_releva_a_nadie()
    {
        var (handler, catalogo, _) = DesactivacionDelPrincipal(Coordinador);
        var apoyo = new CambiarActivacionUsuarioCommandHandler(
            new GestionCuentasFalsa { [Apoyo] = CuentaPropia("GestorCae", id: Apoyo) }, ActorCon("Administrador"), EnSuTenant,
            new CaeManager.Application.Tests.Clientes.TransaccionDeComandoFalsa(), new CaeManager.Application.Tests.Clientes.BloqueoCarteraUsuarioFalso(),
            catalogo, new DirectorioDestinosCarteraFalso(new DestinoCartera(false, "GestorCae", Coordinador, EsOperadorDelegado: false)), new DirectorioRolesEnOrigen(), HayOtroAdministrador, new AvisoSinGestorCaeAnotado(), CaeManager.Application.Tests.Comercial.OutboundCerradoTenantTecFijo.Abierto(), new CaeManager.Application.Tests.Operaciones.ResponsabilidadInboundFalsa());
        _ = handler;

        (await apoyo.Handle(new(Apoyo, false), default)).EsExitoso.Should().BeTrue();

        PrincipalDe(catalogo).Should().Be(Cuenta);
        catalogo.CambiosDeMarca.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_el_relevo_pierde_la_carrera_la_desactivacion_no_se_confirma()
    {
        var (handler, catalogo, transaccion) = DesactivacionDelPrincipal(Coordinador);
        catalogo.PierdeLaCarrera = true;

        (await handler.Handle(new(Cuenta, false), default)).EsFallido.Should().BeTrue();

        transaccion.Confirmadas.Should().Be(0);
        transaccion.Deshechas.Should().Be(1);
    }

    // ---------- Cartera del Gestor CAE al desactivarlo (decisión de Chris del 2026-11-14) ----------

    private static readonly Guid Destino = Guid.NewGuid();
    // Perezosas: Beneficiario1 y Beneficiario2 se inicializan más abajo en el fichero.
    private static readonly Lazy<AsignacionOperacion> _operacionUno = new(() => Operacion(Beneficiario1, Tenant));
    private static readonly Lazy<AsignacionOperacion> _operacionDos = new(() => Operacion(Beneficiario2, Tenant));
    private static AsignacionOperacion OperacionUno => _operacionUno.Value;
    private static AsignacionOperacion OperacionDos => _operacionDos.Value;

    private sealed record EscenarioDeCartera(
        CambiarActivacionUsuarioCommandHandler Handler, CatalogoIncorporacionCarteraFalso Catalogo,
        TransaccionDeComandoFalsa Transaccion, AvisoSinGestorCaeAnotado Aviso, GestionCuentasFalsa Cuentas,
        BloqueoCarteraUsuarioFalso Bloqueo, DirectorioDestinosPorUsuario Destinos);

    /// <summary>
    /// <see cref="Cuenta"/> es un Gestor CAE con Beneficiario Uno (principal) y Beneficiario Dos enteros en su
    /// cartera; <see cref="Destino"/>, otro Gestor CAE activo del mismo Operador CAE, ya apoya en Beneficiario Uno.
    /// </summary>
    private static EscenarioDeCartera DesactivacionDeGestorConCartera(
        string rolActor = "Administrador", bool identityConfirmaAlActor = true, Guid? tenantOrigen = null,
        IEncargoDeAdministracionActual? encargo = null, CaeManager.Application.Comercial.LineaOutbound.IOutboundCerradoTenantTec? outbound = null,
        CaeManager.Application.Tests.Operaciones.ResponsabilidadInboundFalsa? inbound = null)
    {
        var catalogo = new CatalogoIncorporacionCarteraFalso { IncorporacionDirectaComoLaReal = true };
        catalogo.RegistrarAsignable(Tenant, OperacionUno, "Beneficiario Uno");
        catalogo.RegistrarAsignable(Tenant, OperacionDos, "Beneficiario Dos");
        catalogo.CarterasUniversales.Add((Tenant, Cuenta, new TenantEnCarteraDeGestor(Beneficiario1, "Beneficiario Uno")));
        catalogo.CarterasUniversales.Add((Tenant, Cuenta, new TenantEnCarteraDeGestor(Beneficiario2, "Beneficiario Dos")));
        catalogo.CarterasVivas.Add((Tenant, new CarteraVivaDeOperacion(OperacionUno.Id, Beneficiario1, "Beneficiario Uno", Cuenta, "GestorCae", true, null)));
        catalogo.CarterasVivas.Add((Tenant, new CarteraVivaDeOperacion(OperacionUno.Id, Beneficiario1, "Beneficiario Uno", Destino, "GestorCae", false, null)));
        catalogo.CarterasVivas.Add((Tenant, new CarteraVivaDeOperacion(OperacionDos.Id, Beneficiario2, "Beneficiario Dos", Cuenta, "GestorCae", false, null)));

        var roles = new DirectorioRolesEnOrigen();
        if (identityConfirmaAlActor) roles.Asignar(Actor, Tenant, rolActor);
        roles.Asignar(Coordinador, Tenant, "CoordinadorCae");

        var destinos = new DirectorioDestinosPorUsuario();
        destinos.Cuentas[Cuenta] = new DestinoCartera(true, "GestorCae", Coordinador, EsOperadorDelegado: false, Tenant);
        destinos.Cuentas[Destino] = new DestinoCartera(true, "GestorCae", Coordinador, EsOperadorDelegado: false, Tenant);

        var cuentas = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae"), [Destino] = CuentaPropia("GestorCae", id: Destino) };
        var transaccion = new TransaccionDeComandoFalsa();
        var bloqueo = new BloqueoCarteraUsuarioFalso();
        var aviso = new AvisoSinGestorCaeAnotado();
        var handler = new CambiarActivacionUsuarioCommandHandler(
            cuentas, ActorCon(rolActor, tenantOrigen), EnSuTenant, transaccion, bloqueo, catalogo, destinos, roles, HayOtroAdministrador, aviso, outbound ?? CaeManager.Application.Tests.Comercial.OutboundCerradoTenantTecFijo.Abierto(), inbound ?? new CaeManager.Application.Tests.Operaciones.ResponsabilidadInboundFalsa(),
            encargo);
        return new(handler, catalogo, transaccion, aviso, cuentas, bloqueo, destinos);
    }

    /// <summary>«A nadie por ahora», confirmado en el diálogo.</summary>
    private static CambiarActivacionUsuarioCommand SinDestino(Guid usuarioId) => new(usuarioId, false, SinDestinoConfirmado: true);

    private static void HacerTemporal(CatalogoIncorporacionCarteraFalso catalogo, Guid usuarioId, Guid propietarioTenantId)
    {
        var i = catalogo.CarterasVivas.FindIndex(c => c.Cartera.UsuarioId == usuarioId && c.Cartera.PropietarioTenantId == propietarioTenantId);
        catalogo.CarterasVivas[i] = (catalogo.CarterasVivas[i].OperadorTenantId,
            catalogo.CarterasVivas[i].Cartera with { VigenciaHasta = DateTime.UtcNow.AddDays(10) });
    }

    private static Guid? PrincipalDe(CatalogoIncorporacionCarteraFalso catalogo, Guid asignacionOperacionId) =>
        catalogo.CarterasVivas
            .Where(c => c.Cartera.AsignacionOperacionId == asignacionOperacionId && c.Cartera.EsPrincipal)
            .Select(c => (Guid?)c.Cartera.UsuarioId).SingleOrDefault();

    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    public async Task Desactivar_a_un_Gestor_CAE_con_destino_de_otro_equipo_pasa_cada_cartera_y_la_marca_sin_aviso(string rolActor)
    {
        var e = DesactivacionDeGestorConCartera(rolActor: rolActor);
        e.Destinos.Cuentas[Destino] = e.Destinos.Cuentas[Destino] with { CoordinadorUsuarioId = Guid.NewGuid() };

        var resultado = await e.Handler.Handle(new(Cuenta, false, Destino), default);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : null);
        e.Cuentas.Escrituras.Should().Equal($"activacion:{Cuenta}:False");
        e.Catalogo.Retiradas.Select(r => (r.PropietarioTenantId, r.OperadorTenantId, r.UsuarioId, r.ActorUsuarioId, r.TenantActivo))
            .Should().BeEquivalentTo([(Beneficiario1, Tenant, Cuenta, Actor, (Guid?)Beneficiario1), (Beneficiario2, Tenant, Cuenta, Actor, (Guid?)Beneficiario2)]);
        e.Catalogo.IncorporacionesDirectas.Should().BeEquivalentTo(
            [(Beneficiario1, Tenant, OperacionUno.Id, Destino, (Guid?)Beneficiario1), (Beneficiario2, Tenant, OperacionDos.Id, Destino, (Guid?)Beneficiario2)],
            "la reasignación abre una Asignación de Cartera nueva del destino en cada operación, no reescribe la del desactivado");
        PrincipalDe(e.Catalogo, OperacionUno.Id).Should().Be(Destino, "la marca va con la cartera reasignada, no al Coordinador CAE");
        e.Catalogo.CambiosDeMarca.Select(c => c.Paso).Should().NotContain("relevar");
        e.Catalogo.CarterasVivas.Should().NotContain(c => c.Cartera.UsuarioId == Cuenta, "nadie desactivado conserva una cartera viva");
        e.Aviso.Avisos.Should().BeEmpty("ningún Tenant beneficiario se quedó sin Gestor CAE");
        e.Transaccion.Confirmadas.Should().Be(1);
        e.Bloqueo.Exclusivos.Should().Equal(Cuenta);
        e.Bloqueo.Compartidos.Should().Contain(Destino, "el destino no puede estar desactivándose a la vez");
    }

    /// <summary>
    /// D3 (DN-7): la baja se permite y el alta no. Al desactivar con destino, la cartera sobre un Tenant beneficiario con
    /// Outbound cerrado (Tenant TEC participante sin línea Outbound vigente) se retira sin traspasarse; la de los demás pasa
    /// al destino como siempre, y la desactivación se confirma.
    /// </summary>
    [Fact]
    public async Task D3_al_desactivar_con_destino_la_cartera_de_un_Tenant_beneficiario_con_Outbound_cerrado_se_retira_sin_traspasarse()
    {
        var outbound = new CaeManager.Application.Tests.Comercial.OutboundCerradoTenantTecFijo(t => t == Beneficiario2);
        var e = DesactivacionDeGestorConCartera(outbound: outbound);

        var resultado = await e.Handler.Handle(new(Cuenta, false, Destino), default);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : null);
        e.Cuentas.Escrituras.Should().Equal($"activacion:{Cuenta}:False");
        e.Catalogo.Retiradas.Select(r => r.PropietarioTenantId).Should().BeEquivalentTo([Beneficiario1, Beneficiario2]);
        e.Catalogo.IncorporacionesDirectas.Select(i => i.Item1).Should().Equal([Beneficiario1],
            "el destino no recibe una Asignación de Cartera nueva sobre el Tenant beneficiario cerrado");
        outbound.Preguntados.Should().Contain(Tenant, "EP-4: decide también el Tenant de origen del Operador CAE, que aquí está abierto");
        e.Transaccion.Confirmadas.Should().Be(1);
    }

    /// <summary>
    /// D3 sobre el Operador CAE (EP-4, ronda 3): con el Tenant de origen del Operador CAE cerrado y los Tenants
    /// beneficiarios abiertos, ninguna cartera se traspasa (sería un alta para un Operador CAE sin línea P); todas se retiran
    /// y la desactivación se confirma (DN-7).
    /// </summary>
    [Fact]
    public async Task D3_al_desactivar_con_destino_y_el_Operador_CAE_cerrado_ninguna_cartera_se_traspasa()
    {
        var outbound = new CaeManager.Application.Tests.Comercial.OutboundCerradoTenantTecFijo(t => t == Tenant);
        var e = DesactivacionDeGestorConCartera(outbound: outbound);

        var resultado = await e.Handler.Handle(new(Cuenta, false, Destino), default);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : null);
        e.Catalogo.Retiradas.Select(r => r.PropietarioTenantId).Should().BeEquivalentTo([Beneficiario1, Beneficiario2]);
        e.Catalogo.IncorporacionesDirectas.Should().BeEmpty("el destino no recibe carteras de un Operador CAE cerrado");
        outbound.Preguntados.Should().Contain(Tenant);
        e.Transaccion.Confirmadas.Should().Be(1);
    }

    [Fact]
    public async Task Desactivar_a_un_Gestor_CAE_sin_destino_retira_su_cartera_y_avisa_solo_de_los_que_quedan_sin_ningun_Gestor_CAE()
    {
        var e = DesactivacionDeGestorConCartera();

        var resultado = await e.Handler.Handle(SinDestino(Cuenta), default);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : null);
        e.Cuentas.Escrituras.Should().Equal($"activacion:{Cuenta}:False");
        e.Catalogo.Retiradas.Select(r => r.PropietarioTenantId).Should().BeEquivalentTo([Beneficiario1, Beneficiario2]);
        e.Catalogo.IncorporacionesDirectas.Should().BeEmpty("sin destino nadie recibe una cartera nueva de Gestor CAE");
        e.Catalogo.CarterasVivas.Should().NotContain(c => c.Cartera.UsuarioId == Cuenta);
        PrincipalDe(e.Catalogo, OperacionUno.Id).Should().Be(Coordinador, "la marca sigue el relevo de ADR-011 § 2.7");
        var aviso = e.Aviso.Avisos.Should().ContainSingle().Subject;
        aviso.OperadorTenantId.Should().Be(Tenant, "se avisa en el Tenant propietario de la cuenta desactivada");
        aviso.SinGestorCae.Select(t => t.PropietarioTenantId).Should().Equal(
            [Beneficiario2], "Beneficiario Uno sigue con el Gestor CAE que ya tenía su cartera entera y sin fecha de fin");
        e.Transaccion.Confirmadas.Should().Be(1);
    }

    [Fact]
    public async Task Con_cartera_y_sin_decision_explicita_no_se_desactiva_ni_se_retira_nada()
    {
        // El diálogo se abrió sin cartera y otra sesión la incorporó antes de confirmar: null no es «A nadie».
        var e = DesactivacionDeGestorConCartera();

        var resultado = await e.Handler.Handle(new(Cuenta, false), default);

        resultado.Error.Codigo.Should().Be(CambiarActivacionUsuarioCommandHandler.DecisionDeCarteraRequerida.Codigo);
        e.Transaccion.Confirmadas.Should().Be(0);
        e.Transaccion.Deshechas.Should().Be(1, "la desactivación ya escrita se deshace");
        e.Catalogo.Retiradas.Should().BeEmpty();
        e.Aviso.Avisos.Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_cartera_la_desactivacion_no_pide_decision()
    {
        var e = DesactivacionDeGestorConCartera();
        e.Catalogo.CarterasUniversales.Clear();

        (await e.Handler.Handle(new(Cuenta, false), default)).EsExitoso.Should().BeTrue();
        e.Transaccion.Confirmadas.Should().Be(1);
    }

    [Fact]
    public async Task Destino_y_sin_destino_a_la_vez_se_rechaza_sin_escribir()
    {
        var e = DesactivacionDeGestorConCartera();

        (await e.Handler.Handle(new(Cuenta, false, Destino, SinDestinoConfirmado: true), default)).Error
            .Should().Be(CambiarActivacionUsuarioCommandHandler.DecisionDeCarteraAmbigua);
        e.Transaccion.Ejecutadas.Should().Be(0);
    }

    /// <summary>
    /// Tres Tenants: el Administrador de A administra por Encargo de administración las cuentas de B, y B es
    /// Operador CAE externo de C. La cartera del Gestor CAE de B sobre C no es visible desde A como origen.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fuera_del_Tenant_de_origen_desactivar_a_un_Gestor_CAE_falla_cerrado(bool conDestino)
    {
        var tenantA = Guid.NewGuid();
        var tenantC = Guid.NewGuid();
        var e = DesactivacionDeGestorConCartera(tenantOrigen: tenantA, encargo: new EncargoPlenoFijo());
        e.Catalogo.CarterasUniversales.Add((Tenant, Cuenta, new TenantEnCarteraDeGestor(tenantC, "Tenant C")));

        var resultado = await e.Handler.Handle(
            conDestino ? new(Cuenta, false, Destino) : SinDestino(Cuenta), default);

        resultado.Error.Should().Be(CambiarActivacionUsuarioCommandHandler.CarteraFueraDelTenantDeOrigen);
        e.Transaccion.Ejecutadas.Should().Be(0);
        e.Cuentas.Escrituras.Should().BeEmpty("la cuenta sigue activa");
        e.Catalogo.Retiradas.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_destino_pendiente_de_activar_se_rechaza()
    {
        var e = DesactivacionDeGestorConCartera();
        e.Cuentas[Destino] = CuentaPropia("GestorCae", pendiente: true, id: Destino);

        (await e.Handler.Handle(new(Cuenta, false, Destino), default)).Error.Codigo
            .Should().Be(CambiarActivacionUsuarioCommandHandler.DestinoPendienteDeActivar.Codigo);
        e.Transaccion.Confirmadas.Should().Be(0);
        e.Catalogo.Retiradas.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_destino_para_quien_no_es_Gestor_CAE_se_rechaza_en_vez_de_ignorarse()
    {
        var e = DesactivacionDeGestorConCartera();
        e.Cuentas[Cuenta] = CuentaPropia("CoordinadorCae");

        (await e.Handler.Handle(new(Cuenta, false, Destino), default)).Error
            .Should().Be(CambiarActivacionUsuarioCommandHandler.DestinoSoloAlDesactivar);
        e.Transaccion.Ejecutadas.Should().Be(0);
    }

    [Fact]
    public async Task Si_el_destino_ya_tenia_solo_una_parte_del_Tenant_beneficiario_se_deshace_todo()
    {
        // YaEnCartera por una cartera parcial o una fila heredada: no es una cartera entera bajo esa operación.
        var e = DesactivacionDeGestorConCartera();
        e.Catalogo.YaEnCarteraPor.Add((Destino, Beneficiario2));

        var resultado = await e.Handler.Handle(new(Cuenta, false, Destino), default);

        resultado.Error.Codigo.Should().Be(CambiarActivacionUsuarioCommandHandler.DestinoConCarteraIncompleta.Codigo);
        e.Transaccion.Confirmadas.Should().Be(0);
        e.Transaccion.Deshechas.Should().Be(1, "las retiradas ya escritas se deshacen con la transacción");
        e.Aviso.Avisos.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_el_destino_solo_apoyaba_con_fecha_de_fin_se_deshace_todo()
    {
        var e = DesactivacionDeGestorConCartera();
        HacerTemporal(e.Catalogo, Destino, Beneficiario1);

        var resultado = await e.Handler.Handle(new(Cuenta, false, Destino), default);

        resultado.Error.Codigo.Should().Be(CambiarActivacionUsuarioCommandHandler.DestinoConCarteraIncompleta.Codigo);
        e.Transaccion.Confirmadas.Should().Be(0);
    }

    [Fact]
    public async Task Un_apoyo_temporal_del_desactivado_se_retira_sin_reasignarlo()
    {
        var e = DesactivacionDeGestorConCartera();
        HacerTemporal(e.Catalogo, Cuenta, Beneficiario2);

        (await e.Handler.Handle(new(Cuenta, false, Destino), default)).EsExitoso.Should().BeTrue();

        e.Catalogo.Retiradas.Select(r => r.PropietarioTenantId).Should().BeEquivalentTo([Beneficiario1, Beneficiario2]);
        e.Catalogo.IncorporacionesDirectas.Select(i => i.PropietarioTenantId).Should().Equal(
            [Beneficiario1], "el apoyo temporal no pasa al destino");
        e.Aviso.Avisos.Should().ContainSingle().Which.SinGestorCae.Select(t => t.PropietarioTenantId).Should().Equal(Beneficiario2);
    }

    [Fact]
    public async Task La_cartera_nueva_del_destino_nace_principal_si_el_desactivado_lo_era()
    {
        var e = DesactivacionDeGestorConCartera();
        var i = e.Catalogo.CarterasVivas.FindIndex(c => c.Cartera.UsuarioId == Cuenta && c.Cartera.PropietarioTenantId == Beneficiario2);
        e.Catalogo.CarterasVivas[i] = (Tenant, e.Catalogo.CarterasVivas[i].Cartera with { EsPrincipal = true });

        (await e.Handler.Handle(new(Cuenta, false, Destino), default)).EsExitoso.Should().BeTrue();

        PrincipalDe(e.Catalogo, OperacionDos.Id).Should().Be(Destino);
        e.Catalogo.CambiosDeMarca.Should().NotContain(c => c.Paso == "encender" && c.AsignacionOperacionId == OperacionDos.Id,
            "la marca llega con la cartera nueva: el cierre de la anterior la apagó y la nueva nace principal");
        e.Aviso.Avisos.Should().BeEmpty();
    }

    [Fact]
    public async Task Desactivar_sin_poder_confirmar_la_autoridad_sobre_la_cartera_no_toca_ni_la_cuenta_ni_la_cartera()
    {
        // La sesión dice Administrador, pero Identity ya no lo confirma: gestiona cuentas por el claim,
        // no tiene autoridad sobre la cartera.
        var e = DesactivacionDeGestorConCartera(identityConfirmaAlActor: false);

        var resultado = await e.Handler.Handle(SinDestino(Cuenta), default);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(AutoridadSobreCarteraDeGestorCae.SinAutoridad.Codigo);
        e.Transaccion.Confirmadas.Should().Be(0);
        e.Transaccion.Deshechas.Should().Be(1, "la desactivación ya escrita se deshace");
        e.Catalogo.Retiradas.Should().BeEmpty();
        e.Aviso.Avisos.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sin_autoridad_sobre_cuentas_un_Coordinador_CAE_no_desactiva_ni_reasigna(bool destinoDeSuEquipo)
    {
        var e = DesactivacionDeGestorConCartera(rolActor: "CoordinadorCae");
        e.Destinos.Cuentas[Cuenta] = e.Destinos.Cuentas[Cuenta] with { CoordinadorUsuarioId = Actor };
        e.Destinos.Cuentas[Destino] = e.Destinos.Cuentas[Destino] with
        {
            CoordinadorUsuarioId = destinoDeSuEquipo ? Actor : Coordinador
        };

        (await e.Handler.Handle(new(Cuenta, false, Destino), default)).Error.Should().Be(AutoridadSobreCuentas.SinAutoridad);

        e.Transaccion.Ejecutadas.Should().Be(0);
        e.Cuentas.Escrituras.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_destino_de_otro_Tenant_se_rechaza_y_no_se_escribe_nada(bool comoOperadorCaeExterno)
    {
        var e = DesactivacionDeGestorConCartera();
        var ajeno = Guid.NewGuid();
        // Sin entrada: no es alcanzable desde el Tenant de origen. Con ella: es la cuenta de un Operador CAE externo.
        if (comoOperadorCaeExterno)
            e.Destinos.Cuentas[ajeno] = new DestinoCartera(true, "GestorCae", null, EsOperadorDelegado: true, OtroTenant);

        var resultado = await e.Handler.Handle(new(Cuenta, false, ajeno), default);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(AutoridadSobreCarteraDeGestorCae.GestorNoAlcanzable.Codigo);
        e.Transaccion.Confirmadas.Should().Be(0);
        e.Catalogo.Retiradas.Should().BeEmpty();
        e.Catalogo.IncorporacionesDirectas.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_destino_desactivado_se_rechaza()
    {
        var e = DesactivacionDeGestorConCartera();
        e.Destinos.Cuentas[Destino] = new DestinoCartera(false, "GestorCae", Coordinador, EsOperadorDelegado: false, Tenant);

        var resultado = await e.Handler.Handle(new(Cuenta, false, Destino), default);

        resultado.Error.Codigo.Should().Be(CambiarActivacionUsuarioCommandHandler.DestinoDesactivado.Codigo);
        e.Transaccion.Confirmadas.Should().Be(0);
        e.Catalogo.Retiradas.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_destino_que_no_es_Gestor_CAE_se_rechaza()
    {
        var e = DesactivacionDeGestorConCartera();
        e.Destinos.Cuentas[Destino] = new DestinoCartera(true, "CoordinadorCae", null, EsOperadorDelegado: false, Tenant);

        (await e.Handler.Handle(new(Cuenta, false, Destino), default)).Error.Codigo
            .Should().Be(AutoridadSobreCarteraDeGestorCae.CuentaNoEsGestorCae.Codigo);
        e.Catalogo.Retiradas.Should().BeEmpty();
    }

    [Fact]
    public async Task El_destino_no_puede_ser_el_propio_desactivado_ni_pedirse_al_reactivar()
    {
        var e = DesactivacionDeGestorConCartera();

        (await e.Handler.Handle(new(Cuenta, false, Cuenta), default)).Error.Should().Be(CambiarActivacionUsuarioCommandHandler.DestinoEsElDesactivado);
        (await e.Handler.Handle(new(Cuenta, true, Destino), default)).Error.Should().Be(CambiarActivacionUsuarioCommandHandler.DestinoSoloAlDesactivar);
        e.Transaccion.Ejecutadas.Should().Be(0);
    }

    [Fact]
    public async Task Una_operacion_que_ya_no_admite_cartera_nueva_queda_sin_Gestor_CAE_aunque_haya_destino()
    {
        var e = DesactivacionDeGestorConCartera();
        e.Catalogo.Asignables.RemoveAll(a => a.Asignable.PropietarioTenantId == Beneficiario2);

        (await e.Handler.Handle(new(Cuenta, false, Destino), default)).EsExitoso.Should().BeTrue();

        e.Catalogo.IncorporacionesDirectas.Select(i => i.PropietarioTenantId).Should().Equal(Beneficiario1);
        e.Aviso.Avisos.Should().ContainSingle().Which.SinGestorCae.Select(t => t.PropietarioTenantId).Should().Equal(Beneficiario2);
    }

    [Fact]
    public async Task Si_una_retirada_pierde_la_carrera_no_se_confirma_nada_ni_se_avisa()
    {
        var e = DesactivacionDeGestorConCartera();
        e.Catalogo.PierdeLaCarrera = true;

        var resultado = await e.Handler.Handle(SinDestino(Cuenta), default);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(CambiarActivacionUsuarioCommandHandler.PrincipalNoRelevado.Codigo, "falla la retirada, no otra guarda anterior");
        e.Catalogo.Retiradas.Should().NotBeEmpty("se llegó a pedir la retirada");

        e.Transaccion.Confirmadas.Should().Be(0);
        e.Aviso.Avisos.Should().BeEmpty("el aviso solo sale con la transacción confirmada");
    }

    [Fact]
    public async Task Una_cuenta_que_ya_no_es_Gestor_CAE_pero_conserva_su_cartera_no_se_desactiva()
    {
        // El cambio de rol no cierra las carteras de Gestor CAE: desactivarla las dejaría vivas sin decisión.
        var e = DesactivacionDeGestorConCartera();
        e.Cuentas[Cuenta] = CuentaPropia("Consulta");

        var resultado = await e.Handler.Handle(SinDestino(Cuenta), default);

        resultado.Error.Codigo.Should().Be(CambiarActivacionUsuarioCommandHandler.CarteraDeOtroRol.Codigo);
        e.Transaccion.Confirmadas.Should().Be(0);
        e.Catalogo.Retiradas.Should().BeEmpty();
        e.Aviso.Avisos.Should().BeEmpty();
    }

    [Fact]
    public async Task El_rol_que_decide_es_el_leido_bajo_el_candado()
    {
        // Al empezar era Consulta; cuando el candado se concede, ya es Gestor CAE con cartera: hace falta decisión.
        var e = DesactivacionDeGestorConCartera();
        e.Cuentas[Cuenta] = CuentaPropia("Consulta");
        e.Bloqueo.AlBloquearExclusivo = () => e.Cuentas[Cuenta] = CuentaPropia("GestorCae");

        var resultado = await e.Handler.Handle(new(Cuenta, false), default);

        resultado.Error.Codigo.Should().Be(CambiarActivacionUsuarioCommandHandler.DecisionDeCarteraRequerida.Codigo);
        e.Transaccion.Confirmadas.Should().Be(0);
        e.Catalogo.Retiradas.Should().BeEmpty();
    }

    [Fact]
    public async Task Una_cartera_bajo_otra_operacion_del_mismo_Tenant_beneficiario_no_se_pasa_a_la_operacion_vigente()
    {
        // La cartera del desactivado sobre Beneficiario Dos no está bajo la operación que hoy admite cartera nueva.
        var e = DesactivacionDeGestorConCartera();
        e.Catalogo.Asignables.RemoveAll(a => a.Asignable.PropietarioTenantId == Beneficiario2);
        e.Catalogo.RegistrarAsignable(Tenant, Operacion(Beneficiario2, Tenant), "Beneficiario Dos");

        (await e.Handler.Handle(new(Cuenta, false, Destino), default)).EsExitoso.Should().BeTrue();

        e.Catalogo.Retiradas.Select(r => r.PropietarioTenantId).Should().BeEquivalentTo([Beneficiario1, Beneficiario2]);
        e.Catalogo.IncorporacionesDirectas.Select(i => i.PropietarioTenantId).Should().Equal(Beneficiario1);
        e.Aviso.Avisos.Should().ContainSingle().Which.SinGestorCae.Select(t => t.PropietarioTenantId).Should().Equal(Beneficiario2);
    }

    [Fact]
    public async Task El_aviso_cuenta_como_sin_Gestor_CAE_al_que_solo_le_queda_el_relevo_de_un_Coordinador_CAE()
    {
        // Beneficiario Uno: el desactivado era el principal y no queda ningún otro Gestor CAE. La marca va al
        // Coordinador CAE, cuya cartera no es de Gestor CAE: el Tenant beneficiario entra en el aviso.
        var e = DesactivacionDeGestorConCartera();
        e.Catalogo.CarterasVivas.RemoveAll(c => c.Cartera.UsuarioId == Destino);

        (await e.Handler.Handle(SinDestino(Cuenta), default)).EsExitoso.Should().BeTrue();

        PrincipalDe(e.Catalogo, OperacionUno.Id).Should().Be(Coordinador, "premisa: el relevo dejó una cartera viva de Coordinador CAE");
        e.Aviso.Avisos.Should().ContainSingle().Which.SinGestorCae.Select(t => t.PropietarioTenantId)
            .Should().BeEquivalentTo([Beneficiario1, Beneficiario2]);
    }

    [Fact]
    public async Task El_aviso_cuenta_como_sin_Gestor_CAE_al_que_solo_le_queda_un_apoyo_temporal()
    {
        var e = DesactivacionDeGestorConCartera();
        HacerTemporal(e.Catalogo, Destino, Beneficiario1);

        (await e.Handler.Handle(SinDestino(Cuenta), default)).EsExitoso.Should().BeTrue();

        e.Aviso.Avisos.Should().ContainSingle().Which.SinGestorCae.Select(t => t.PropietarioTenantId)
            .Should().BeEquivalentTo([Beneficiario1, Beneficiario2]);
    }

    /// <summary>El aviso a los Administradores tiene sus propios tests; aquí se anota lo que se pidió.</summary>
    private sealed class AvisoSinGestorCaeAnotado : IAvisoDeCarteraSinGestorCae
    {
        public List<(Guid OperadorTenantId, string NombreDesactivado, IReadOnlyList<TenantEnCarteraDeGestor> SinGestorCae)> Avisos { get; } = [];

        public Task AvisarAsync(
            Guid operadorTenantId, string nombreDesactivado, IReadOnlyList<TenantEnCarteraDeGestor> sinGestorCae,
            CancellationToken cancellationToken)
        {
            Avisos.Add((operadorTenantId, nombreDesactivado, sinGestorCae));
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Una_cuenta_que_ya_no_existe_pide_recargar_la_lista()
    {
        var puerto = new GestionCuentasFalsa();

        (await new CambiarActivacionUsuarioCommandHandler(puerto, ActorCon("Administrador"), EnSuTenant, new CaeManager.Application.Tests.Clientes.TransaccionDeComandoFalsa(), new CaeManager.Application.Tests.Clientes.BloqueoCarteraUsuarioFalso(), new CatalogoIncorporacionCarteraFalso(), new DirectorioDestinosCarteraFalso(null), new DirectorioRolesEnOrigen(), HayOtroAdministrador, new AvisoSinGestorCaeAnotado(), CaeManager.Application.Tests.Comercial.OutboundCerradoTenantTecFijo.Abierto(), new CaeManager.Application.Tests.Operaciones.ResponsabilidadInboundFalsa()).Handle(new(Cuenta, false), default))
            .Error.Should().Be(AutoridadSobreCuentas.CuentaInexistente);
    }

    [Fact]
    public async Task Solo_se_elimina_una_cuenta_pendiente_de_activacion_y_sin_cartera_vigente()
    {
        var activada = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae", pendiente: false) };
        (await new EliminarUsuarioPendienteCommandHandler(activada, ActorCon("Administrador"), EnSuTenant, new TransaccionDeComandoFalsa(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso()).Handle(new(Cuenta, VersionLeida), default))
            .Error.Should().Be(EliminarUsuarioPendienteCommandHandler.NoPendiente);

        var conCartera = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae", pendiente: true), ConVinculoOperativo = true };
        (await new EliminarUsuarioPendienteCommandHandler(conCartera, ActorCon("Administrador"), EnSuTenant, new TransaccionDeComandoFalsa(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso()).Handle(new(Cuenta, VersionLeida), default))
            .Error.Should().Be(EliminarUsuarioPendienteCommandHandler.CarteraVigente);

        activada.Escrituras.Should().BeEmpty();
        conCartera.Escrituras.Should().BeEmpty();

        var pendiente = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae", pendiente: true) };
        (await new EliminarUsuarioPendienteCommandHandler(pendiente, ActorCon("DireccionCae"), EnSuTenant, new TransaccionDeComandoFalsa(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso()).Handle(new(Cuenta, VersionLeida), default))
            .EsExitoso.Should().BeTrue("control positivo");
        pendiente.Escrituras.Should().Equal($"eliminar:{Cuenta}");
    }

    [Fact]
    public async Task No_se_emite_un_enlace_de_activacion_para_una_cuenta_ya_activada()
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae", pendiente: false) };

        var resultado = await new GenerarActivacionUsuarioCommandHandler(puerto, ActorCon("Administrador"), EnSuTenant)
            .Handle(new GenerarActivacionUsuarioCommand(Cuenta), default);

        resultado.Error.Should().Be(GenerarActivacionUsuarioCommandHandler.YaActivada);
        puerto.Escrituras.Should().BeEmpty();
    }

    /// <summary>
    /// Revisión puente del incremento del 2026-10-30: el enlace de activación vuelve a quien
    /// lo pide, así que reenviarlo o corregir el correo de un Administrador pendiente es
    /// quedarse con la cuenta. Dirección CAE no concede Administrador, tampoco así.
    /// </summary>
    // Sin rol: lo que deja el alta de un Administrador cuyo rol no llegó a asignarse.
    [Theory]
    [InlineData("Administrador")]
    [InlineData(null)]
    public async Task Direccion_CAE_no_emite_ni_corrige_el_enlace_de_un_Administrador_pendiente(string? rol)
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia(rol, pendiente: true) };
        var actor = ActorCon("DireccionCae");

        (await new GenerarActivacionUsuarioCommandHandler(puerto, actor, EnSuTenant).Handle(new(Cuenta), default))
            .Error.Should().Be(AutoridadSobreCuentas.SoloUnAdministradorActivaAdministrador);
        (await new CorregirCorreoCuentaPendienteCommandHandler(puerto, actor, EnSuTenant).Handle(new(Cuenta, "dir@x.test"), default))
            .Error.Should().Be(AutoridadSobreCuentas.SoloUnAdministradorActivaAdministrador);

        puerto.Escrituras.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_Administrador_reenvia_y_corrige_el_enlace_de_otro_Administrador_pendiente()
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("Administrador", pendiente: true) };
        var actor = ActorCon("Administrador");

        (await new GenerarActivacionUsuarioCommandHandler(puerto, actor, EnSuTenant).Handle(new(Cuenta), default))
            .EsExitoso.Should().BeTrue();
        (await new CorregirCorreoCuentaPendienteCommandHandler(puerto, actor, EnSuTenant).Handle(new(Cuenta, "otro@x.test"), default))
            .EsExitoso.Should().BeTrue();
    }

    // ---------- Corregir el correo de una cuenta pendiente (H9) ----------

    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    public async Task Quien_puede_crear_la_cuenta_corrige_su_correo_mientras_sigue_pendiente(string rol)
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae", pendiente: true) };

        var resultado = await new CorregirCorreoCuentaPendienteCommandHandler(puerto, ActorCon(rol), EnSuTenant)
            .Handle(new(Cuenta, "  corregida@x.test "), default);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be("token-nuevo");
        puerto.Escrituras.Should().Equal($"corregirCorreo:{Cuenta}:corregida@x.test");
    }

    [Theory]
    [InlineData("CoordinadorCae")]
    [InlineData("GestorCae")]
    [InlineData("Consulta")]
    [InlineData("Cliente")]
    [InlineData(null)]
    public async Task Sin_autoridad_sobre_cuentas_no_se_corrige_el_correo(string? rol)
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae", pendiente: true) };

        var resultado = await new CorregirCorreoCuentaPendienteCommandHandler(puerto, ActorCon(rol), EnSuTenant)
            .Handle(new(Cuenta, "corregida@x.test"), default);

        resultado.Error.Should().Be(AutoridadSobreCuentas.SinAutoridad);
        puerto.Escrituras.Should().BeEmpty();
        puerto.Lecturas.Should().BeEmpty("sin autoridad ni siquiera se lee la cuenta");
    }

    [Fact]
    public async Task No_se_corrige_el_correo_de_una_cuenta_que_no_es_del_Tenant_activo()
    {
        var puerto = new GestionCuentasFalsa
        {
            [Cuenta] = CuentaPropia("GestorCae", pendiente: true) with { EsPropiaDelTenantActual = false },
        };

        var resultado = await new CorregirCorreoCuentaPendienteCommandHandler(puerto, ActorCon("Administrador"), EnSuTenant)
            .Handle(new(Cuenta, "corregida@x.test"), default);

        resultado.Error.Should().Be(AutoridadSobreCuentas.NoEncontrado);
        puerto.Escrituras.Should().BeEmpty();
    }

    [Fact]
    public async Task No_se_corrige_el_correo_de_una_cuenta_ya_activada()
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae", pendiente: false) };

        var resultado = await new CorregirCorreoCuentaPendienteCommandHandler(puerto, ActorCon("Administrador"), EnSuTenant)
            .Handle(new(Cuenta, "corregida@x.test"), default);

        resultado.Error.Should().Be(GenerarActivacionUsuarioCommandHandler.YaActivada);
        puerto.Escrituras.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_la_cuenta_se_activa_entre_la_comprobacion_y_la_escritura_el_desenlace_es_el_mismo()
    {
        var puerto = new GestionCuentasFalsa
        {
            [Cuenta] = CuentaPropia("GestorCae", pendiente: true),
            SeActivaAntesDeCorregir = true,
        };

        var resultado = await new CorregirCorreoCuentaPendienteCommandHandler(puerto, ActorCon("Administrador"), EnSuTenant)
            .Handle(new(Cuenta, "corregida@x.test"), default);

        resultado.Error.Should().Be(GenerarActivacionUsuarioCommandHandler.YaActivada);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Sin_correo_nuevo_no_se_corrige_nada(string correo)
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae", pendiente: true) };

        var resultado = await new CorregirCorreoCuentaPendienteCommandHandler(puerto, ActorCon("Administrador"), EnSuTenant)
            .Handle(new(Cuenta, correo), default);

        resultado.Error.Should().Be(CorregirCorreoCuentaPendienteCommandHandler.CorreoObligatorio);
        puerto.Escrituras.Should().BeEmpty();
    }

    /// <summary>
    /// El mismo correo no es una corrección: sería un reenvío disfrazado, auditado como
    /// si la dirección hubiera cambiado. Para eso está «Reenviar correo de activación».
    /// </summary>
    [Fact]
    public async Task El_mismo_correo_no_es_una_correccion()
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae", pendiente: true) };

        var resultado = await new CorregirCorreoCuentaPendienteCommandHandler(puerto, ActorCon("Administrador"), EnSuTenant)
            .Handle(new(Cuenta, "C@X.test"), default);

        resultado.Error.Should().Be(CorregirCorreoCuentaPendienteCommandHandler.MismoCorreo);
        puerto.Escrituras.Should().BeEmpty();
    }

    // ---------- Cartera en el alta (2026-09-28) ----------

    private static readonly Guid Beneficiario1 = Guid.NewGuid();
    private static readonly Guid Beneficiario2 = Guid.NewGuid();
    private static readonly Guid BeneficiarioDeOtroOperador = Guid.NewGuid();

    /// <summary>
    /// Catálogo con los dos Tenants beneficiarios que opera el Operador CAE
    /// (<see cref="Tenant"/>) y uno que opera otro Operador CAE.
    /// </summary>
    private static CatalogoIncorporacionCarteraFalso CatalogoConOperaciones()
    {
        var catalogo = new CatalogoIncorporacionCarteraFalso();
        catalogo.RegistrarAsignable(Tenant, Operacion(Beneficiario1, Tenant), "Beneficiario Uno");
        catalogo.RegistrarAsignable(Tenant, Operacion(Beneficiario2, Tenant), "Beneficiario Dos");
        catalogo.RegistrarAsignable(OtroTenant, Operacion(BeneficiarioDeOtroOperador, OtroTenant), "Ajeno");
        return catalogo;
    }

    private static AsignacionOperacion Operacion(Guid propietario, Guid operador) =>
        AsignacionOperacion.Externa(
            propietario, operador, ServicioCae.Outbound, AmbitoAsignacion.Universal,
            DateTime.UtcNow.AddDays(-30), null, DateTime.UtcNow);

    [Fact]
    public async Task El_alta_de_un_Gestor_CAE_crea_la_cuenta_y_una_cartera_por_Tenant_en_una_sola_transaccion()
    {
        var puerto = new GestionCuentasFalsa();
        var catalogo = CatalogoConOperaciones();
        var transaccion = new TransaccionDeComandoFalsa();

        var resultado = await NuevoAlta(puerto, ActorCon("Administrador"), EnSuTenant, catalogo, transaccion)
            .Handle(Alta("GestorCae", tenantsCartera: [Beneficiario1, Beneficiario2]), default);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : "");
        var usuarioId = resultado.Valor.UsuarioId;
        puerto.Escrituras.Should().Equal($"crear:{usuarioId}", $"rol:{usuarioId}:GestorCae");
        transaccion.Ejecutadas.Should().Be(1);
        transaccion.Confirmadas.Should().Be(1);

        // Cada cartera, con su Tenant beneficiario como Tenant activo (RLS de las
        // carteras) y sobre la operación que eligió el catálogo, no quien llama.
        catalogo.IncorporacionesDirectas.Should().BeEquivalentTo(new[]
        {
            (Beneficiario1, Tenant, catalogo.Asignables[0].Asignable.AsignacionOperacionId, usuarioId, (Guid?)Beneficiario1),
            (Beneficiario2, Tenant, catalogo.Asignables[1].Asignable.AsignacionOperacionId, usuarioId, (Guid?)Beneficiario2),
        });
        catalogo.TenantsAlGuardar.Should().Equal(Beneficiario1, Beneficiario2);
    }

    /// <summary>
    /// D3 (DN-4, DN-7): el alta de un Gestor CAE con cartera es un alta de Asignación de Cartera en cada Tenant
    /// beneficiario, y se decide por ese Tenant, no por el Tenant activo (el Operador CAE, que está abierto). Si Outbound
    /// está cerrado para uno de ellos, no queda ni la cuenta ni ninguna cartera.
    /// </summary>
    [Fact]
    public async Task Con_un_Tenant_beneficiario_de_la_cartera_con_Outbound_cerrado_no_se_crea_la_cuenta_ni_su_cartera()
    {
        var puerto = new GestionCuentasFalsa();
        var catalogo = CatalogoConOperaciones();
        var transaccion = new TransaccionDeComandoFalsa();
        var outbound = new CaeManager.Application.Tests.Comercial.OutboundCerradoTenantTecFijo(t => t == Beneficiario2);

        var resultado = await NuevoAlta(puerto, ActorCon("Administrador"), EnSuTenant, catalogo, transaccion, outbound: outbound)
            .Handle(Alta("GestorCae", tenantsCartera: [Beneficiario1, Beneficiario2]), default);

        resultado.Error.Should().Be(CaeManager.Application.Comercial.LineaOutbound.ErroresLimiteTenantTec.OutboundCerrado);
        transaccion.Confirmadas.Should().Be(0);
        transaccion.Deshechas.Should().Be(1, "la cuenta y la cartera de Beneficiario1 ya escritas se deshacen");
        catalogo.IncorporacionesDirectas.Select(i => i.Item1).Should().NotContain(Beneficiario2);
        catalogo.TenantsAlGuardar.Should().NotContain(Beneficiario2);
    }

    /// <summary>
    /// Control del anterior: con Outbound cerrado solo para un Tenant que no está en la cartera, el alta pasa con sus dos
    /// carteras.
    /// </summary>
    [Fact]
    public async Task Con_los_Tenants_beneficiarios_de_la_cartera_abiertos_el_alta_pasa_aunque_otro_Tenant_este_cerrado()
    {
        var puerto = new GestionCuentasFalsa();
        var catalogo = CatalogoConOperaciones();
        var transaccion = new TransaccionDeComandoFalsa();
        var outbound = new CaeManager.Application.Tests.Comercial.OutboundCerradoTenantTecFijo(t => t == BeneficiarioDeOtroOperador);

        var resultado = await NuevoAlta(puerto, ActorCon("Administrador"), EnSuTenant, catalogo, transaccion, outbound: outbound)
            .Handle(Alta("GestorCae", tenantsCartera: [Beneficiario1, Beneficiario2]), default);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : "");
        transaccion.Confirmadas.Should().Be(1);
        catalogo.TenantsAlGuardar.Should().Equal(Beneficiario1, Beneficiario2);
    }

    /// <summary>
    /// D3 (EP-4): con los Tenants beneficiarios de la cartera abiertos y el Tenant de origen del Operador CAE (el Tenant
    /// activo) cerrado, el alta con cartera tampoco pasa: no queda ni la cuenta ni ninguna cartera. Fija que el handler
    /// pregunta también por el Operador CAE, no solo por cada Tenant beneficiario.
    /// </summary>
    [Fact]
    public async Task Con_el_Operador_CAE_con_Outbound_cerrado_no_se_crea_la_cuenta_ni_su_cartera()
    {
        var puerto = new GestionCuentasFalsa();
        var catalogo = CatalogoConOperaciones();
        var transaccion = new TransaccionDeComandoFalsa();
        var outbound = new CaeManager.Application.Tests.Comercial.OutboundCerradoTenantTecFijo(t => t == Tenant);

        var resultado = await NuevoAlta(puerto, ActorCon("Administrador"), EnSuTenant, catalogo, transaccion, outbound: outbound)
            .Handle(Alta("GestorCae", tenantsCartera: [Beneficiario1, Beneficiario2]), default);

        resultado.Error.Should().Be(CaeManager.Application.Comercial.LineaOutbound.ErroresLimiteTenantTec.OutboundCerrado);
        outbound.Preguntados.Should().Contain(Tenant);
        transaccion.Confirmadas.Should().Be(0);
        catalogo.IncorporacionesDirectas.Should().BeEmpty();
        catalogo.TenantsAlGuardar.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_Tenant_que_no_opera_el_Operador_CAE_no_entra_en_la_cartera_ni_deja_cuenta()
    {
        var puerto = new GestionCuentasFalsa();
        var catalogo = CatalogoConOperaciones();
        var transaccion = new TransaccionDeComandoFalsa();

        var resultado = await NuevoAlta(puerto, ActorCon("Administrador"), EnSuTenant, catalogo, transaccion)
            .Handle(Alta("GestorCae", tenantsCartera: [Beneficiario1, BeneficiarioDeOtroOperador]), default);

        resultado.Error.Should().Be(CrearUsuarioCommandHandler.EmpresaNoAsignable);
        puerto.Escrituras.Should().BeEmpty();
        catalogo.IncorporacionesDirectas.Should().BeEmpty();
        transaccion.Ejecutadas.Should().Be(0);
    }

    [Fact]
    public async Task Si_la_operacion_deja_de_estar_vigente_a_mitad_del_alta_no_queda_ni_la_cuenta()
    {
        var puerto = new GestionCuentasFalsa();
        var catalogo = CatalogoConOperaciones();
        catalogo.AnularAlIncorporar = MotivoAnulacionSolicitudCartera.OperacionNoVigente;
        var transaccion = new TransaccionDeComandoFalsa();

        var resultado = await NuevoAlta(puerto, ActorCon("Administrador"), EnSuTenant, catalogo, transaccion)
            .Handle(Alta("GestorCae", tenantsCartera: [Beneficiario1]), default);

        resultado.Error.Should().Be(CrearUsuarioCommandHandler.EmpresaNoAsignable);
        transaccion.Deshechas.Should().Be(1, "la cuenta ya creada se deshace con la transacción");
        transaccion.Confirmadas.Should().Be(0);
        catalogo.TenantsAlGuardar.Should().BeEmpty();
    }

    [Theory]
    [InlineData("CoordinadorCae")]
    [InlineData("Consulta")]
    public async Task Un_rol_que_no_lleva_cartera_no_se_da_de_alta_con_Tenants(string rol)
    {
        var puerto = new GestionCuentasFalsa();
        var catalogo = CatalogoConOperaciones();

        var resultado = await NuevoAlta(puerto, ActorCon("Administrador"), EnSuTenant, catalogo)
            .Handle(Alta(rol, tenantsCartera: [Beneficiario1]), default);

        resultado.Error.Should().Be(CrearUsuarioCommandHandler.CarteraSoloParaGestorCae);
        puerto.Escrituras.Should().BeEmpty();
        catalogo.IncorporacionesDirectas.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    public async Task Operacion_no_concede_roles_de_Propiedad_una_cuenta_de_Propiedad_no_recibe_cartera(string rol)
    {
        var puerto = new GestionCuentasFalsa();
        var catalogo = CatalogoConOperaciones();

        var resultado = await NuevoAlta(puerto, ActorCon("Administrador"), EnSuTenant, catalogo)
            .Handle(Alta(rol, tenantsCartera: [Beneficiario1]), default);

        resultado.Error.Should().Be(CrearUsuarioCommandHandler.CarteraSoloParaGestorCae);
        puerto.Escrituras.Should().BeEmpty();
        catalogo.IncorporacionesDirectas.Should().BeEmpty();
    }

    [Fact]
    public async Task Desde_el_Context_Workspace_de_otro_Tenant_el_alta_no_lleva_cartera()
    {
        var puerto = new GestionCuentasFalsa();
        var catalogo = CatalogoConOperaciones();

        // Su Tenant de origen (el Operador CAE) es OtroTenant, y la cuenta nacería en Tenant.
        var resultado = await NuevoAlta(puerto, ActorCon("Administrador", OtroTenant), EnSuTenant, catalogo)
            .Handle(Alta("GestorCae", tenantsCartera: [BeneficiarioDeOtroOperador]), default);

        resultado.Error.Should().Be(CrearUsuarioCommandHandler.CarteraSoloDesdeTuOrganizacion);
        puerto.Escrituras.Should().BeEmpty();
        catalogo.IncorporacionesDirectas.Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_autoridad_sobre_cuentas_no_se_consulta_ni_se_asigna_cartera()
    {
        var puerto = new GestionCuentasFalsa();
        var catalogo = CatalogoConOperaciones();

        var resultado = await NuevoAlta(puerto, ActorCon("CoordinadorCae"), EnSuTenant, catalogo)
            .Handle(Alta("GestorCae", tenantsCartera: [Beneficiario1]), default);

        resultado.Error.Should().Be(AutoridadSobreCuentas.SinAutoridad);
        puerto.Escrituras.Should().BeEmpty();
        catalogo.IncorporacionesDirectas.Should().BeEmpty();
    }

    [Fact]
    public async Task Con_cartera_un_fallo_al_asignar_el_rol_deshace_el_alta_entera()
    {
        var puerto = new GestionCuentasFalsa { FallarAlAsignarRol = true };
        var catalogo = CatalogoConOperaciones();
        var transaccion = new TransaccionDeComandoFalsa();

        var resultado = await NuevoAlta(puerto, ActorCon("Administrador"), EnSuTenant, catalogo, transaccion)
            .Handle(Alta("GestorCae", tenantsCartera: [Beneficiario1]), default);

        resultado.EsFallido.Should().BeTrue();
        transaccion.Deshechas.Should().Be(1);
        catalogo.IncorporacionesDirectas.Should().BeEmpty();

        // Control: sin cartera, el fallo del rol no deshace el alta (contrato anterior).
        var sinCartera = new TransaccionDeComandoFalsa();
        var alta = await NuevoAlta(new GestionCuentasFalsa { FallarAlAsignarRol = true }, ActorCon("Administrador"), EnSuTenant, catalogo, sinCartera)
            .Handle(Alta("GestorCae"), default);
        alta.EsExitoso.Should().BeTrue();
        alta.Valor.FalloAlAsignarRol.Should().NotBeNull();
        sinCartera.Confirmadas.Should().Be(1);
    }

    [Fact]
    public async Task La_lista_de_empresas_del_alta_solo_se_ofrece_a_quien_gestiona_cuentas_en_su_propio_Tenant()
    {
        var catalogo = CatalogoConOperaciones();

        (await new ObtenerEmpresasAsignablesEnAltaQueryHandler(ActorCon("Administrador"), EnSuTenant, catalogo)
                .Handle(new(), default))
            .Select(e => e.TenantId).Should().Equal(Beneficiario1, Beneficiario2);

        (await new ObtenerEmpresasAsignablesEnAltaQueryHandler(ActorCon("GestorCae"), EnSuTenant, catalogo)
                .Handle(new(), default))
            .Should().BeEmpty("sin autoridad sobre cuentas");

        (await new ObtenerEmpresasAsignablesEnAltaQueryHandler(ActorCon("Administrador", OtroTenant), EnSuTenant, catalogo)
                .Handle(new(), default))
            .Should().BeEmpty("en el Context Workspace de otro Tenant");
    }

    // ---------- Encargo de administración: cuentas con rol de Propiedad (decisión D-8, 2026-10-08) ----------

    /// <summary>
    /// Quien administra por Encargo de administración: una persona del Operador CAE externo
    /// (Tenant de origen distinto del que opera) cuyo rol efectivo en el Tenant propietario es
    /// Administrador o Dirección CAE.
    /// </summary>
    private static CurrentUserServiceFalso QuienAdministraPorEncargo(string rolElevado = "Administrador") =>
        ActorCon(rolElevado, OtroTenant);

    private static CambiarActivacionUsuarioCommandHandler NuevoCambioDeActivacion(
        IGestionCuentasUsuario puerto, ICurrentUserService actor, IEncargoDeAdministracionActual? encargoActual = null) =>
        new(puerto, actor, EnSuTenant, new CaeManager.Application.Tests.Clientes.TransaccionDeComandoFalsa(),
            new CaeManager.Application.Tests.Clientes.BloqueoCarteraUsuarioFalso(), new CatalogoIncorporacionCarteraFalso(),
            new DirectorioDestinosCarteraFalso(null), new DirectorioRolesEnOrigen(), HayOtroAdministrador, new AvisoSinGestorCaeAnotado(), CaeManager.Application.Tests.Comercial.OutboundCerradoTenantTecFijo.Abierto(),
            new CaeManager.Application.Tests.Operaciones.ResponsabilidadInboundFalsa(), encargoActual);

    [Theory]
    [InlineData("Administrador", "Administrador")]
    [InlineData("Administrador", "DireccionCae")]
    [InlineData("DireccionCae", "Administrador")]
    [InlineData("DireccionCae", "DireccionCae")]
    public async Task Quien_administra_por_encargo_no_actua_sobre_una_cuenta_con_rol_de_Propiedad(
        string rolElevado, string rolDeLaCuenta)
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia(rolDeLaCuenta, pendiente: true) };
        var actor = QuienAdministraPorEncargo(rolElevado);
        var esperado = CuentasConRolDePropiedad.SoloElTenantPropietario;

        (await new EditarUsuarioCommandHandler(puerto, actor, EnSuTenant, new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso()).Handle(Edicion(rolDeLaCuenta), default))
            .Error.Should().Be(esperado, "ni siquiera conservando su rol: cambiarle el nombre ya es gestionarla");
        (await new EditarUsuarioCommandHandler(puerto, actor, EnSuTenant, new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso()).Handle(Edicion("GestorCae"), default))
            .Error.Should().Be(esperado, "degradarla tampoco");
        // Asignar un rol suelto es solo del Administrador: a Dirección CAE la para antes su falta de autoridad.
        (await new AsignarRolACuentaCommandHandler(puerto, actor, EnSuTenant, new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso())
                .Handle(new AsignarRolACuentaCommand(Cuenta, "Consulta", VersionLeida), default))
            .Error.Should().Be(rolElevado == "Administrador" ? esperado : AutoridadSobreCuentas.SinAutoridad);
        (await NuevoCambioDeActivacion(puerto, actor).Handle(new(Cuenta, false), default)).Error.Should().Be(esperado);
        (await NuevoCambioDeActivacion(puerto, actor).Handle(new(Cuenta, true), default)).Error.Should().Be(esperado);
        (await new EliminarUsuarioPendienteCommandHandler(puerto, actor, EnSuTenant, new TransaccionDeComandoFalsa(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso()).Handle(new(Cuenta, VersionLeida), default))
            .Error.Should().Be(esperado);
        (await new GenerarActivacionUsuarioCommandHandler(puerto, actor, EnSuTenant).Handle(new(Cuenta), default))
            .Error.Should().Be(esperado);
        (await new CorregirCorreoCuentaPendienteCommandHandler(puerto, actor, EnSuTenant).Handle(new(Cuenta, "desviado@x.test"), default))
            .Error.Should().Be(esperado, "corregirle el correo desviaría su enlace de activación a quien lo pide");

        puerto.Escrituras.Should().BeEmpty("ninguno de los seis comandos llega a escribir");
    }

    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    public async Task Quien_administra_por_encargo_no_concede_un_rol_de_Propiedad(string rolDePropiedad)
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae") };
        var actor = QuienAdministraPorEncargo();

        (await NuevoAlta(puerto, actor, EnSuTenant).Handle(Alta(rolDePropiedad), default))
            .Error.Codigo.Should().Be("Usuarios.RolReservadoAlTenantDeOrigen");
        (await new EditarUsuarioCommandHandler(puerto, actor, EnSuTenant, new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso()).Handle(Edicion(rolDePropiedad), default))
            .Error.Codigo.Should().Be("Usuarios.RolReservadoAlTenantDeOrigen");
        (await new AsignarRolACuentaCommandHandler(puerto, actor, EnSuTenant, new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso())
                .Handle(new AsignarRolACuentaCommand(Cuenta, rolDePropiedad, VersionLeida), default))
            .Error.Codigo.Should().Be("Usuarios.RolReservadoAlTenantDeOrigen");

        puerto.Escrituras.Should().BeEmpty();
    }

    // Decisión del 2026-10-15: con encargo pleno (Tenant propietario sin Administrador propio),
    // el Operador CAE externo es Administrador sin excepciones, también sobre las cuentas de Propiedad.
    // La cuenta pendiente que gestiona es de Dirección CAE: una cuenta Administrador pendiente cuenta
    // como Administrador propio (app_tenant_tiene_administrador_propio) y el encargo no sería pleno.
    [Fact]
    public async Task Con_encargo_pleno_quien_administra_por_encargo_concede_y_gestiona_las_cuentas_de_Propiedad()
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("DireccionCae", pendiente: true) };
        var actor = QuienAdministraPorEncargo();
        var pleno = new EncargoPlenoFijo();

        (await new CrearUsuarioCommandHandler(puerto, actor, EnSuTenant, new CatalogoIncorporacionCarteraFalso(),
                new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), CaeManager.Application.Tests.Comercial.OutboundCerradoTenantTecFijo.Abierto(), encargoActual: pleno)
            .Handle(Alta("Administrador"), default)).EsExitoso.Should().BeTrue("da de alta al Administrador propio");
        (await new EditarUsuarioCommandHandler(puerto, actor, EnSuTenant, new TransaccionDeComandoFalsa(),
                new AsignacionAutomaticaInerte(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso(), encargoActual: pleno)
            .Handle(Edicion("DireccionCae"), default)).EsExitoso.Should().BeTrue();
        (await new GenerarActivacionUsuarioCommandHandler(puerto, actor, EnSuTenant, encargoActual: pleno)
            .Handle(new(Cuenta), default)).EsExitoso.Should().BeTrue();
        (await new CorregirCorreoCuentaPendienteCommandHandler(puerto, actor, EnSuTenant, encargoActual: pleno)
            .Handle(new(Cuenta, "nuevo@x.test"), default)).EsExitoso.Should().BeTrue();
        (await new EliminarUsuarioPendienteCommandHandler(puerto, actor, EnSuTenant, new TransaccionDeComandoFalsa(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso(), encargoActual: pleno)
            .Handle(new(Cuenta, VersionLeida), default)).EsExitoso.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_encargo_pleno_asigna_roles_de_Propiedad_y_cambia_la_activacion_de_sus_cuentas_y_sin_pleno_no(bool pleno)
    {
        // Mismo actor (Administrador por encargo desde el Operador CAE) y mismas cuentas: lo único que
        // cambia es si el encargo es pleno. Sin pleno, el encargo eleva pero rigen las exclusiones.
        var encargo = new EncargoPlenoFijo(pleno);
        var actor = QuienAdministraPorEncargo();
        var sinRol = Guid.NewGuid();
        var puerto = new GestionCuentasFalsa
        {
            [Cuenta] = CuentaPropia("DireccionCae"),
            [sinRol] = CuentaPropia(null, id: sinRol),
        };

        AsignarRolACuentaCommandHandler Asignar() => new(puerto, actor, EnSuTenant, new TransaccionDeComandoFalsa(),
            new AsignacionAutomaticaInerte(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso(), encargo);

        var conceder = await Asignar().Handle(new AsignarRolACuentaCommand(sinRol, "Administrador", VersionLeida), default);
        // AsignarRolACuenta solo da rol a una cuenta sin rol: sobre la de Dirección CAE, con pleno la
        // para «ya tiene rol» (pasó la regla del destino) y sin pleno la regla del destino.
        var sobrePropiedad = await Asignar().Handle(new AsignarRolACuentaCommand(Cuenta, "Consulta", VersionLeida), default);
        var desactivar = await NuevoCambioDeActivacion(puerto, actor, encargo).Handle(new(Cuenta, false), default);

        if (pleno)
        {
            conceder.EsExitoso.Should().BeTrue("con encargo pleno concede el rol Administrador");
            sobrePropiedad.Error.Should().Be(AsignarRolACuentaCommandHandler.CuentaConRol,
                "la regla del destino ya no la para; la para que ya tenga rol");
            desactivar.EsExitoso.Should().BeTrue("con encargo pleno desactiva una cuenta de Dirección CAE");
            puerto.Escrituras.Should().NotBeEmpty();
        }
        else
        {
            conceder.Error.Codigo.Should().Be("Usuarios.RolReservadoAlTenantDeOrigen");
            sobrePropiedad.Error.Should().Be(CuentasConRolDePropiedad.SoloElTenantPropietario);
            desactivar.Error.Should().Be(CuentasConRolDePropiedad.SoloElTenantPropietario);
            puerto.Escrituras.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task Con_encargo_pleno_el_selector_ofrece_los_roles_reservados()
    {
        var handler = new CaeManager.Application.Usuarios.Queries.ObtenerRolesNoAsignables.ObtenerRolesNoAsignablesQueryHandler(
            QuienAdministraPorEncargo(), EnSuTenant, encargoActual: new EncargoPlenoFijo());

        (await handler.Handle(new(), default)).Should().BeEmpty();
    }

    /// <summary>Un encargo que eleva; pleno salvo que se diga lo contrario.</summary>
    private sealed class EncargoPlenoFijo(bool pleno = true) : IEncargoDeAdministracionActual
    {
        private static readonly Guid Encargo = Guid.NewGuid();

        public Task<Guid?> EncargoQueElevaAsync() => Task.FromResult<Guid?>(Encargo);

        public Guid? EncargoDeLaUltimaResolucion(Guid asignacionOperacionId) => Encargo;

        public Task<Guid?> EncargoPlenoAsync() => Task.FromResult<Guid?>(pleno ? Encargo : null);

        public bool EncargoPlenoDeLaUltimaResolucion(Guid asignacionOperacionId) => pleno;
    }

    [Fact]
    public async Task Quien_administra_por_encargo_si_gestiona_las_cuentas_con_rol_de_Operacion()
    {
        // Control positivo: la regla del destino no cierra de más. El encargo existe justo para esto.
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae", pendiente: true) };
        var actor = QuienAdministraPorEncargo();

        (await NuevoAlta(puerto, actor, EnSuTenant).Handle(Alta("GestorCae"), default)).EsExitoso.Should().BeTrue();
        (await new EditarUsuarioCommandHandler(puerto, actor, EnSuTenant, new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso()).Handle(Edicion("CoordinadorCae"), default))
            .EsExitoso.Should().BeTrue();
        (await new GenerarActivacionUsuarioCommandHandler(puerto, actor, EnSuTenant).Handle(new(Cuenta), default))
            .EsExitoso.Should().BeTrue();
        (await new EliminarUsuarioPendienteCommandHandler(puerto, actor, EnSuTenant, new TransaccionDeComandoFalsa(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso()).Handle(new(Cuenta, VersionLeida), default))
            .EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Un_Administrador_propio_si_edita_otra_cuenta_Administrador_de_su_Tenant()
    {
        // Control positivo: la regla mira la posición de quien actúa, no el rol de la cuenta a secas.
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("Administrador", pendiente: true) };
        var administradorPropio = ActorCon("Administrador");

        (await new EditarUsuarioCommandHandler(puerto, administradorPropio, EnSuTenant, new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso()).Handle(Edicion("Administrador"), default))
            .EsExitoso.Should().BeTrue();
        (await new GenerarActivacionUsuarioCommandHandler(puerto, administradorPropio, EnSuTenant).Handle(new(Cuenta), default))
            .EsExitoso.Should().BeTrue();
    }

    [Fact]
    public void La_regla_del_destino_falla_cerrada_sin_Tenant_de_origen_o_sin_Tenant_activo()
    {
        CuentasConRolDePropiedad.VerificarDestino(["Administrador"], null, Tenant, false).Error
            .Should().Be(CuentasConRolDePropiedad.SoloElTenantPropietario);
        CuentasConRolDePropiedad.VerificarDestino(["DireccionCae"], OtroTenant, null, false).Error
            .Should().Be(CuentasConRolDePropiedad.SoloElTenantPropietario);
        CuentasConRolDePropiedad.VerificarDestino(["GestorCae"], null, Tenant, false).EsExitoso.Should().BeTrue();
        CuentasConRolDePropiedad.VerificarDestino(["Administrador"], Tenant, Tenant, false).EsExitoso.Should().BeTrue();
    }

    [Fact]
    public void Con_encargo_pleno_la_regla_del_destino_admite_cuentas_de_Propiedad_desde_el_Operador()
    {
        CuentasConRolDePropiedad.VerificarDestino(["Administrador"], OtroTenant, Tenant, false).Error
            .Should().Be(CuentasConRolDePropiedad.SoloElTenantPropietario);
        CuentasConRolDePropiedad.VerificarDestino(["Administrador"], OtroTenant, Tenant, true).EsExitoso.Should().BeTrue();
    }

    // ---------- Primer usuario elegible (ADR-011 § 2.7, enmienda 2026-10-08, punto 4) ----------
    // Qué hace el puerto con la cuenta lo prueba PrincipalSinRelevoTests; aquí, que cada hecho
    // lo dispara dentro de su transacción, solo para los tres perfiles y solo en el propio Tenant.

    [Theory]
    [InlineData("CoordinadorCae", true)]
    [InlineData("DireccionCae", true)]
    [InlineData("Administrador", true)]
    [InlineData("GestorCae", false)]
    [InlineData("Consulta", false)]
    public async Task El_alta_de_una_cuenta_avisa_de_un_posible_primer_elegible_solo_con_perfil_que_puede_serlo(string rol, bool avisa)
    {
        var puerto = new GestionCuentasFalsa();
        var automatica = new AsignacionAutomaticaInerte();
        var transaccion = new TransaccionDeComandoFalsa();

        var resultado = await NuevoAlta(puerto, ActorCon("Administrador"), EnSuTenant, transaccion: transaccion, automatica: automatica)
            .Handle(Alta(rol, permiso: true), default);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : "");
        automatica.PrimerosElegibles.Select(p => p.OperadorTenantId).Should().Equal(avisa ? [Tenant] : Array.Empty<Guid>());
        if (avisa)
            automatica.PrimerosElegibles.Single().UsuarioId.Should().Be(resultado.Valor.UsuarioId);
        transaccion.Confirmadas.Should().Be(1);
    }

    [Fact]
    public async Task Si_la_asignacion_al_primer_elegible_pierde_la_carrera_el_alta_no_se_confirma()
    {
        var transaccion = new TransaccionDeComandoFalsa();

        var resultado = await NuevoAlta(new GestionCuentasFalsa(), ActorCon("Administrador"), EnSuTenant,
                transaccion: transaccion, automatica: new AsignacionAutomaticaInerte { Resultado = false })
            .Handle(Alta("CoordinadorCae"), default);

        resultado.EsFallido.Should().BeTrue();
        transaccion.Confirmadas.Should().Be(0);
    }

    [Theory]
    [InlineData("CoordinadorCae", true)]
    [InlineData("DireccionCae", true)]
    [InlineData("GestorCae", false)]
    public async Task Cambiar_el_rol_de_una_cuenta_avisa_de_un_posible_primer_elegible(string rol, bool avisa)
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("Consulta") };
        var automatica = new AsignacionAutomaticaInerte();
        var transaccion = new TransaccionDeComandoFalsa();

        var resultado = await new EditarUsuarioCommandHandler(puerto, ActorCon("Administrador"), EnSuTenant, transaccion, automatica, HayOtroAdministrador, new BloqueoCarteraUsuarioFalso())
            .Handle(Edicion(rol), default);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : "");
        automatica.PrimerosElegibles.Should().Equal(avisa ? [(Cuenta, Tenant)] : []);
        transaccion.Confirmadas.Should().Be(1, "el cambio de rol y la cartera se confirman juntos");
    }

    [Fact]
    public async Task Si_la_asignacion_pierde_la_carrera_el_cambio_de_rol_se_deshace()
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("Consulta") };
        var transaccion = new TransaccionDeComandoFalsa();

        var resultado = await new EditarUsuarioCommandHandler(
                puerto, ActorCon("Administrador"), EnSuTenant, transaccion, new AsignacionAutomaticaInerte { Resultado = false }, HayOtroAdministrador, new BloqueoCarteraUsuarioFalso())
            .Handle(Edicion("CoordinadorCae"), default);

        resultado.Error.Should().Be(EditarUsuarioCommandHandler.RolNoCambiado);
        transaccion.Deshechas.Should().Be(1);
    }

    [Theory]
    [InlineData("Administrador", true)]
    [InlineData("GestorCae", false)]
    public async Task Asignar_rol_a_una_cuenta_pendiente_avisa_de_un_posible_primer_elegible(string rol, bool avisa)
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia(null, pendiente: true) };
        var automatica = new AsignacionAutomaticaInerte();

        var resultado = await new AsignarRolACuentaCommandHandler(
                puerto, ActorCon("Administrador"), EnSuTenant, new TransaccionDeComandoFalsa(), automatica, HayOtroAdministrador, new BloqueoCarteraUsuarioFalso())
            .Handle(new AsignarRolACuentaCommand(Cuenta, rol, VersionLeida), default);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : "");
        automatica.PrimerosElegibles.Should().Equal(avisa ? [(Cuenta, Tenant)] : []);
    }

    // ---------- Operador CAE externo por Asignación de Operación (decisión 2026-10-30) ----------

    /// <summary>
    /// La persona del Operador CAE externo (Tenant de origen <see cref="OtroTenant"/>) opera el
    /// Tenant beneficiario (<see cref="Tenant"/>) por una Asignación de Operación vigente, sin
    /// Encargo de administración: su rol efectivo allí es su perfil de origen.
    /// </summary>
    private static CurrentUserServiceFalso PersonaDelOperadorCaeExterno(string rol) => ActorCon(rol, OtroTenant);

    private static readonly IEncargoDeAdministracionActual PorAsignacionDeOperacion = new OperaPorAsignacionFija(true);

    [Fact]
    public async Task Operador_CAE_externo_su_Administrador_con_Asignacion_de_Operacion_concede_Administrador_en_el_Tenant_beneficiario()
    {
        var actor = PersonaDelOperadorCaeExterno("Administrador");

        var alta = new GestionCuentasFalsa();
        (await new CrearUsuarioCommandHandler(alta, actor, EnSuTenant, new CatalogoIncorporacionCarteraFalso(),
                new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), CaeManager.Application.Tests.Comercial.OutboundCerradoTenantTecFijo.Abierto(), PorAsignacionDeOperacion)
            .Handle(Alta("Administrador"), default))
            .EsExitoso.Should().BeTrue("el alta de un Administrador en el Tenant beneficiario");
        alta.Escrituras.Should().Contain(e => e.EndsWith(":Administrador"));

        var promocion = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae") };
        var editada = await new EditarUsuarioCommandHandler(promocion, actor, EnSuTenant, new TransaccionDeComandoFalsa(),
                new AsignacionAutomaticaInerte(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso(), PorAsignacionDeOperacion)
            .Handle(Edicion("Administrador"), default);
        editada.EsExitoso.Should().BeTrue(editada.EsFallido ? editada.Error.Mensaje : "");
        promocion.CambiosDeRol.Should().Equal("Administrador");

        var sinRol = new GestionCuentasFalsa { [Cuenta] = CuentaPropia(null, pendiente: true) };
        (await new AsignarRolACuentaCommandHandler(sinRol, actor, EnSuTenant, new TransaccionDeComandoFalsa(),
                new AsignacionAutomaticaInerte(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso(), PorAsignacionDeOperacion)
            .Handle(new AsignarRolACuentaCommand(Cuenta, "Administrador", VersionLeida), default))
            .EsExitoso.Should().BeTrue("completar el alta de un Administrador en el Tenant beneficiario");
    }

    [Theory]
    [InlineData("DireccionCae")]
    [InlineData("CoordinadorCae")]
    [InlineData("GestorCae")]
    public async Task Operador_CAE_externo_ningun_otro_perfil_concede_Administrador_aunque_tenga_Asignacion_de_Operacion(string rol)
    {
        var actor = PersonaDelOperadorCaeExterno(rol);

        var alta = new GestionCuentasFalsa();
        (await new CrearUsuarioCommandHandler(alta, actor, EnSuTenant, new CatalogoIncorporacionCarteraFalso(),
                new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), CaeManager.Application.Tests.Comercial.OutboundCerradoTenantTecFijo.Abierto(), PorAsignacionDeOperacion)
            .Handle(Alta("Administrador"), default))
            .EsFallido.Should().BeTrue();

        var promocion = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae") };
        (await new EditarUsuarioCommandHandler(promocion, actor, EnSuTenant, new TransaccionDeComandoFalsa(),
                new AsignacionAutomaticaInerte(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso(), PorAsignacionDeOperacion)
            .Handle(Edicion("Administrador"), default))
            .EsFallido.Should().BeTrue();

        var sinRol = new GestionCuentasFalsa { [Cuenta] = CuentaPropia(null, pendiente: true) };
        (await new AsignarRolACuentaCommandHandler(sinRol, actor, EnSuTenant, new TransaccionDeComandoFalsa(),
                new AsignacionAutomaticaInerte(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso(), PorAsignacionDeOperacion)
            .Handle(new AsignarRolACuentaCommand(Cuenta, "Administrador", VersionLeida), default))
            .EsFallido.Should().BeTrue();

        alta.Escrituras.Should().BeEmpty();
        promocion.Escrituras.Should().BeEmpty();
        sinRol.Escrituras.Should().BeEmpty();
    }

    // La cuenta se confirma antes de emitir el enlace: que falle la emisión no convierte el alta en un fallo.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_no_se_puede_emitir_el_enlace_el_alta_tiene_exito_sin_token(bool lanza)
    {
        var puerto = new GestionCuentasFalsa
        {
            Token = () => lanza
                ? throw new InvalidOperationException("sin conexión")
                : Result.Fallo<ActivacionEmitida>(Error.Crear("Usuarios.FalloAlEmitirActivacion", "No se pudo emitir.")),
        };

        var resultado = await new CrearUsuarioCommandHandler(puerto, PersonaDelOperadorCaeExterno("Administrador"),
                EnSuTenant, new CatalogoIncorporacionCarteraFalso(), new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), CaeManager.Application.Tests.Comercial.OutboundCerradoTenantTecFijo.Abierto(),
                PorAsignacionDeOperacion)
            .Handle(Alta("Consulta"), default);

        resultado.EsExitoso.Should().BeTrue("la cuenta ya está creada");
        resultado.Valor.UsuarioId.Should().NotBeEmpty();
        resultado.Valor.TokenActivacion.Should().BeNull();
        resultado.Valor.FalloAlAsignarRol.Should().BeNull();
        puerto.Escrituras.Should().Contain(e => e.EndsWith(":Consulta"));
    }

    [Fact]
    public async Task Operador_CAE_externo_Direccion_CAE_choca_con_la_regla_de_rol_no_con_la_de_Tenant()
    {
        // La Asignación de Operación sí la deja pasar por la regla de Tenant
        // (RolesReservadosAlTenantDeOrigen); lo que la para es no ser Administrador.
        var resultado = await new CrearUsuarioCommandHandler(new GestionCuentasFalsa(), PersonaDelOperadorCaeExterno("DireccionCae"),
                EnSuTenant, new CatalogoIncorporacionCarteraFalso(), new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), CaeManager.Application.Tests.Comercial.OutboundCerradoTenantTecFijo.Abierto(),
                PorAsignacionDeOperacion)
            .Handle(Alta("Administrador"), default);

        resultado.Error.Should().Be(AutoridadSobreCuentas.SoloUnAdministradorConcedeAdministrador);
    }

    [Fact]
    public async Task Operador_CAE_externo_su_Administrador_sin_Asignacion_de_Operacion_no_concede_Administrador()
    {
        // Control de la señal: el mismo Administrador del Operador CAE externo, sin Asignación de
        // Operación vigente ni Encargo de administración, es alguien de otro Tenant.
        var promocion = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae") };

        var resultado = await new EditarUsuarioCommandHandler(promocion, PersonaDelOperadorCaeExterno("Administrador"), EnSuTenant,
                new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso(), new OperaPorAsignacionFija(false))
            .Handle(Edicion("Administrador"), default);

        resultado.Error.Codigo.Should().Be("Usuarios.RolReservadoAlTenantDeOrigen");
        promocion.CambiosDeRol.Should().BeEmpty();
    }

    [Fact]
    public async Task Operador_CAE_externo_cuenta_el_rol_efectivo_en_el_Tenant_beneficiario_no_el_de_origen()
    {
        // Administrador en su Operador CAE externo, Dirección CAE donde opera: Dirección CAE nunca.
        var promocion = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae") };

        var resultado = await new EditarUsuarioCommandHandler(promocion, new ActorConRolesDistintos("Administrador", "DireccionCae"),
                EnSuTenant, new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), HayOtroAdministrador, new BloqueoCarteraUsuarioFalso(), PorAsignacionDeOperacion)
            .Handle(Edicion("Administrador"), default);

        resultado.Error.Should().Be(AutoridadSobreCuentas.SoloUnAdministradorConcedeAdministrador);
        promocion.CambiosDeRol.Should().BeEmpty();
    }

    // ---------- Último Administrador del Tenant (decisión 2026-10-30) ----------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task No_se_degrada_al_ultimo_Administrador_ni_a_uno_mismo(bool esSuPropiaCuenta)
    {
        var id = esSuPropiaCuenta ? Actor : Cuenta;
        var puerto = new GestionCuentasFalsa { [id] = CuentaPropia("Administrador", id: id) };
        var administradores = new AdministradoresDelTenantFalso(false);

        var resultado = await new EditarUsuarioCommandHandler(puerto, ActorCon("Administrador"), EnSuTenant,
                new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), administradores, new BloqueoCarteraUsuarioFalso())
            .Handle(new EditarUsuarioCommand(id, "Nombre", "DireccionCae", null, null, false, VersionLeida), default);

        resultado.Error.Should().Be(AutoridadSobreCuentas.UltimoAdministrador);
        puerto.Escrituras.Should().BeEmpty("se rechaza antes de guardar nada, también los datos");
        administradores.Llamadas.Should().Equal($"bloquear:{Tenant}", $"esUltimo:{Tenant}:{id}");
    }

    [Fact]
    public async Task Degradar_un_Administrador_con_otro_en_el_Tenant_si_se_puede_y_vuelve_a_comprobarse_con_candado()
    {
        var administradores = new AdministradoresDelTenantFalso(true);
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("Administrador"), Eventos = administradores.Llamadas };
        var bloqueo = new BloqueoCarteraUsuarioFalso { Eventos = administradores.Llamadas };

        var resultado = await new EditarUsuarioCommandHandler(puerto, ActorCon("Administrador"), EnSuTenant,
                new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), administradores, bloqueo)
            .Handle(Edicion("DireccionCae"), default);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : "");
        puerto.CambiosDeRol.Should().Equal("DireccionCae");
        administradores.Llamadas.Should().Equal($"bloquear:{Tenant}", $"esUltimo:{Tenant}:{Cuenta}", "exclusivo", "datos", "rol");
        bloqueo.Exclusivos.Should().Equal(Cuenta);
    }

    [Theory]
    [InlineData("GestorCae", "Administrador", false)]
    [InlineData("Administrador", "GestorCae", true)]
    [InlineData("Administrador", "Administrador", true)]
    [InlineData("GestorCae", "GestorCae", false)]
    public async Task Una_version_antigua_no_recupera_derechos_ni_deshace_una_promocion(
        string anterior, string vigente, bool permisoAnterior)
    {
        // El último caso tiene exactamente los mismos datos visibles, pero hubo otra escritura.
        var actual = CuentaPropia(vigente) with { Version = Guid.NewGuid() };
        var puerto = new GestionCuentasFalsa { [Cuenta] = actual };
        var handler = new EditarUsuarioCommandHandler(puerto, ActorCon("Administrador"), EnSuTenant,
            new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), HayOtroAdministrador,
            new BloqueoCarteraUsuarioFalso());
        var comando = Edicion(anterior, permisoAnterior);

        foreach (var version in new[] { Guid.Empty, VersionLeida })
        {
            var rechazo = await handler.Handle(comando with { Version = version }, default);
            rechazo.EsFallido.Should().BeTrue();
            rechazo.Error.Codigo.Should().Be("Usuarios.CuentaModificada");
            puerto.Escrituras.Should().BeEmpty();
        }

        (await handler.Handle(comando with { Version = actual.Version }, default)).EsExitoso.Should().BeTrue();
        puerto.Datos.Should().ContainSingle().Which.PermisoConsultarAccesoDocumentosSensibles.Should().Be(permisoAnterior);
        if (anterior != vigente) puerto.CambiosDeRol.Should().Equal(anterior);
    }

    [Fact]
    public async Task La_asignacion_sin_rol_rechaza_una_lista_antigua_aunque_la_cuenta_siga_sin_rol()
    {
        var actual = CuentaPropia(null) with { Version = Guid.NewGuid() };
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia(null) };
        var bloqueo = new BloqueoCarteraUsuarioFalso { AlBloquearExclusivo = () => puerto[Cuenta] = actual };
        var handler = new AsignarRolACuentaCommandHandler(puerto, ActorCon("Administrador"), EnSuTenant,
            new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), HayOtroAdministrador, bloqueo);
        var comando = new AsignarRolACuentaCommand(Cuenta, "Consulta", VersionLeida);

        var durante = await handler.Handle(comando, default);
        bloqueo.Exclusivos.Should().Equal(Cuenta);
        durante.Error.Codigo.Should().Be("Usuarios.CuentaModificada");
        (await handler.Handle(comando, default)).Error.Codigo.Should().Be("Usuarios.CuentaModificada");
        puerto.Escrituras.Should().BeEmpty();

        (await handler.Handle(comando with { Version = actual.Version }, default)).EsExitoso.Should().BeTrue();
        puerto.Escrituras.Should().Equal($"rol:{Cuenta}:Consulta");
    }

    [Fact]
    public async Task Una_confirmacion_antigua_no_borra_la_cuenta_pendiente_que_acaba_de_ser_promovida()
    {
        var promovida = CuentaPropia("Administrador", pendiente: true) with { Version = Guid.NewGuid() };
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("Consulta", pendiente: true) };
        var bloqueo = new BloqueoCarteraUsuarioFalso { AlBloquearExclusivo = () => puerto[Cuenta] = promovida };
        var handler = new EliminarUsuarioPendienteCommandHandler(puerto, ActorCon("Administrador"), EnSuTenant,
            new TransaccionDeComandoFalsa(), HayOtroAdministrador, bloqueo);
        var comando = new EliminarUsuarioPendienteCommand(Cuenta, VersionLeida);

        (await handler.Handle(comando, default)).Error.Codigo.Should().Be("Usuarios.CuentaModificada");
        bloqueo.Exclusivos.Should().Equal(Cuenta);
        (await handler.Handle(comando, default)).Error.Codigo.Should().Be("Usuarios.CuentaModificada");
        puerto.Escrituras.Should().BeEmpty();

        (await handler.Handle(comando with { Version = promovida.Version }, default)).EsExitoso.Should().BeTrue();
        puerto.Escrituras.Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_edicion_no_repone_el_equipo_si_otra_escritura_lo_retiro_antes_del_exclusivo(bool promocion)
    {
        var coordinador = Guid.NewGuid();
        var puerto = new GestionCuentasFalsa
        {
            [Cuenta] = CuentaPropia("GestorCae") with { CoordinadorUsuarioId = coordinador }
        };
        var bloqueo = new BloqueoCarteraUsuarioFalso
        {
            AlBloquearExclusivo = () => puerto[Cuenta] = CuentaPropia(promocion ? "Administrador" : "GestorCae") with { Version = Guid.NewGuid() }
        };

        var resultado = await new EditarUsuarioCommandHandler(puerto, ActorCon("Administrador"), EnSuTenant,
                new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), HayOtroAdministrador, bloqueo)
            .Handle(Edicion("GestorCae") with { CoordinadorUsuarioId = coordinador }, default);

        bloqueo.Exclusivos.Should().Equal(Cuenta);
        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Usuarios.CuentaModificada");
        puerto.Escrituras.Should().BeEmpty();
    }

    [Fact]
    public async Task Quitar_el_equipo_sin_cambiar_el_rol_toma_el_exclusivo_antes_de_escribir_en_cada_intento()
    {
        var eventos = new List<string>();
        var puerto = new GestionCuentasFalsa
        {
            [Cuenta] = CuentaPropia("GestorCae") with { CoordinadorUsuarioId = Guid.NewGuid() },
            Eventos = eventos
        };
        var bloqueo = new BloqueoCarteraUsuarioFalso { Eventos = eventos };
        var administradores = new AdministradoresDelTenantFalso(false);

        var resultado = await new EditarUsuarioCommandHandler(puerto, ActorCon("Administrador"), EnSuTenant,
                new TransaccionQueReintenta(eventos), new AsignacionAutomaticaInerte(), administradores, bloqueo)
            .Handle(Edicion("GestorCae"), default);

        resultado.EsExitoso.Should().BeTrue();
        eventos.Should().Equal("inicio", "exclusivo", "datos", "reintento", "exclusivo", "datos");
        bloqueo.Exclusivos.Should().Equal(Cuenta, Cuenta);
        administradores.Llamadas.Should().BeEmpty();
    }

    [Fact]
    public async Task La_guarda_decide_con_los_roles_de_dentro_de_la_transaccion_no_con_los_leidos_antes()
    {
        // El Command leyó un Gestor CAE; con el candado resulta ser ya el último Administrador.
        var transaccion = new TransaccionDeComandoFalsa();
        var editada = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae") };
        (await new EditarUsuarioCommandHandler(editada, ActorCon("DireccionCae"), EnSuTenant,
                transaccion, new AsignacionAutomaticaInerte(), new AdministradoresDelTenantFalso(false), new BloqueoCarteraUsuarioFalso())
            .Handle(Edicion("CoordinadorCae"), default))
            .Error.Codigo.Should().Be(AutoridadSobreCuentas.UltimoAdministrador.Codigo);
        editada.Escrituras.Should().BeEmpty();
        transaccion.Deshechas.Should().Be(1);

        var desactivada = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae") };
        (await NuevaActivacion(desactivada, ActorCon("DireccionCae"), new TransaccionDeComandoFalsa(), new AdministradoresDelTenantFalso(false))
            .Handle(new(Cuenta, false), default))
            .EsFallido.Should().BeTrue();
        desactivada.Escrituras.Should().BeEmpty();

        var eliminada = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae", pendiente: true) };
        (await new EliminarUsuarioPendienteCommandHandler(eliminada, ActorCon("DireccionCae"), EnSuTenant,
                new TransaccionDeComandoFalsa(), new AdministradoresDelTenantFalso(false), new BloqueoCarteraUsuarioFalso())
            .Handle(new(Cuenta, VersionLeida), default))
            .Error.Should().Be(AutoridadSobreCuentas.UltimoAdministrador);
        eliminada.Escrituras.Should().BeEmpty();
    }

    [Fact]
    public async Task Solo_conceder_Administrador_anticipa_el_bloqueo_del_trigger_sin_comprobar_el_ultimo()
    {
        var administradores = new AdministradoresDelTenantFalso(false);

        var administrador = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("Administrador") };
        (await new EditarUsuarioCommandHandler(administrador, ActorCon("Administrador"), EnSuTenant,
                new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), administradores, new BloqueoCarteraUsuarioFalso())
            .Handle(Edicion("Administrador"), default)).EsExitoso.Should().BeTrue("conservar el rol no lo retira");

        administradores.Llamadas.Should().BeEmpty();
        var gestor = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae"), Eventos = administradores.Llamadas };
        var bloqueo = new BloqueoCarteraUsuarioFalso { Eventos = administradores.Llamadas };
        (await new EditarUsuarioCommandHandler(gestor, ActorCon("Administrador"), EnSuTenant,
                new TransaccionDeComandoFalsa(), new AsignacionAutomaticaInerte(), administradores, bloqueo)
            .Handle(Edicion("Administrador"), default)).EsExitoso.Should().BeTrue("conceder Administrador no retira a nadie");

        administradores.Llamadas.Should().Equal($"bloquear:{Tenant}", "exclusivo", "datos", "rol");
    }

    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    public async Task No_se_desactiva_al_ultimo_Administrador(string actor)
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("Administrador") };
        var transaccion = new TransaccionDeComandoFalsa();
        var administradores = new AdministradoresDelTenantFalso(false);

        var resultado = await NuevaActivacion(puerto, ActorCon(actor), transaccion, administradores).Handle(new(Cuenta, false), default);

        resultado.Error.Codigo.Should().Be(AutoridadSobreCuentas.UltimoAdministrador.Codigo);
        puerto.Escrituras.Should().BeEmpty();
        administradores.Llamadas.Should().Equal($"bloquear:{Tenant}", $"esUltimo:{Tenant}:{Cuenta}");
        transaccion.Ejecutadas.Should().Be(1, "la comprobación va dentro de la transacción que desactiva");
    }

    [Fact]
    public async Task Desactivar_un_Administrador_con_otro_en_el_Tenant_o_reactivarlo_si_se_puede()
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("Administrador") };

        (await NuevaActivacion(puerto, ActorCon("Administrador"), new TransaccionDeComandoFalsa(), new AdministradoresDelTenantFalso(true))
            .Handle(new(Cuenta, false), default)).EsExitoso.Should().BeTrue();

        var sinOtro = new AdministradoresDelTenantFalso(false);
        (await NuevaActivacion(puerto, ActorCon("Administrador"), new TransaccionDeComandoFalsa(), sinOtro)
            .Handle(new(Cuenta, true), default)).EsExitoso.Should().BeTrue("reactivar no retira a nadie");
        sinOtro.Llamadas.Should().BeEmpty();

        puerto.Escrituras.Should().Equal($"activacion:{Cuenta}:False", $"activacion:{Cuenta}:True");
    }

    [Fact]
    public async Task No_se_elimina_al_ultimo_Administrador_aunque_siga_sin_activar()
    {
        var puerto = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("Administrador", pendiente: true) };
        var transaccion = new TransaccionDeComandoFalsa();
        var administradores = new AdministradoresDelTenantFalso(false);

        var resultado = await new EliminarUsuarioPendienteCommandHandler(puerto, ActorCon("Administrador"), EnSuTenant, transaccion, administradores, new BloqueoCarteraUsuarioFalso())
            .Handle(new(Cuenta, VersionLeida), default);

        resultado.Error.Should().Be(AutoridadSobreCuentas.UltimoAdministrador);
        puerto.Escrituras.Should().BeEmpty();
        administradores.Llamadas.Should().Equal($"bloquear:{Tenant}", $"esUltimo:{Tenant}:{Cuenta}");
        transaccion.Ejecutadas.Should().Be(1);

        (await new EliminarUsuarioPendienteCommandHandler(puerto, ActorCon("Administrador"), EnSuTenant,
                new TransaccionDeComandoFalsa(), new AdministradoresDelTenantFalso(true), new BloqueoCarteraUsuarioFalso())
            .Handle(new(Cuenta, VersionLeida), default)).EsExitoso.Should().BeTrue("control positivo: con otro Administrador sí");
        puerto.Escrituras.Should().Equal($"eliminar:{Cuenta}");
    }

    [Fact]
    public async Task La_baja_revalida_el_vinculo_bajo_el_candado_exclusivo_y_no_borra_si_aparecio_mientras()
    {
        var eventos = new List<string>();
        var puerto = new GestionCuentasFalsa
        {
            [Cuenta] = CuentaPropia("GestorCae", pendiente: true),
            VinculosPorConsulta = new Queue<bool>([false, true]),
            Eventos = eventos,
        };
        var bloqueo = new BloqueoCarteraUsuarioFalso { Eventos = eventos };

        var resultado = await new EliminarUsuarioPendienteCommandHandler(
                puerto, ActorCon("Administrador"), EnSuTenant, new TransaccionDeComandoFalsa(), HayOtroAdministrador, bloqueo)
            .Handle(new(Cuenta, VersionLeida), default);

        resultado.Error.Should().Be(EliminarUsuarioPendienteCommandHandler.CarteraVigente);
        eventos.Should().Equal("leer-vinculo", "exclusivo", "leer-vinculo");
        bloqueo.Exclusivos.Should().Equal(Cuenta);
        puerto.Escrituras.Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_Tenant_activo_la_regla_del_ultimo_Administrador_falla_cerrada()
    {
        var administradores = new AdministradoresDelTenantFalso(true);

        (await AutoridadSobreCuentas.VerificarQueNoEsElUltimoAdministradorAsync(
                Cuenta, null, administradores, default))
            .Error.Should().Be(AutoridadSobreCuentas.UltimoAdministrador);
        administradores.Llamadas.Should().BeEmpty();
    }

    // ---------- Dobles ----------

    /// <summary>Otro Administrador en el Tenant: la regla del último Administrador no interviene.</summary>
    private static AdministradoresDelTenantFalso HayOtroAdministrador => new(true);

    private static CambiarActivacionUsuarioCommandHandler NuevaActivacion(
        IGestionCuentasUsuario puerto, ICurrentUserService actor, TransaccionDeComandoFalsa transaccion,
        IAdministradoresDelTenant administradores) =>
        new(puerto, actor, EnSuTenant, transaccion, new CaeManager.Application.Tests.Clientes.BloqueoCarteraUsuarioFalso(),
            new CatalogoIncorporacionCarteraFalso(), new DirectorioDestinosCarteraFalso(null), new DirectorioRolesEnOrigen(),
            administradores, new AvisoSinGestorCaeAnotado(), CaeManager.Application.Tests.Comercial.OutboundCerradoTenantTecFijo.Abierto(),
            new CaeManager.Application.Tests.Operaciones.ResponsabilidadInboundFalsa());

    /// <summary>La operación pudo confirmarse, pero no hay forma de saberlo.</summary>
    private sealed class TransaccionIncierta : ITransaccionDeComando
    {
        public Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Una concesión no usa la transacción sin recuperación.");

        public async Task<Result> EjecutarConRecuperacionAsync(
            Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            (await operacion(cancellationToken)).EsExitoso.Should().BeTrue();
            throw new ConfirmacionDeComandoInciertaException(new TimeoutException());
        }
    }

    private sealed class TransaccionQueReintenta(List<string> eventos) : ITransaccionDeComando
    {
        public async Task<Result> EjecutarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            eventos.Add("inicio");
            var primero = await operacion(cancellationToken);
            if (primero.EsFallido) return primero;
            // Simula un fallo transitorio antes del COMMIT. El doble de cuentas no persiste los datos.
            eventos.Add("reintento");
            return await operacion(cancellationToken);
        }
    }

    private sealed class AdministradoresDelTenantFalso(bool hayOtro) : IAdministradoresDelTenant
    {
        public List<string> Llamadas { get; } = [];

        public Task BloquearAsync(Guid tenantId, CancellationToken cancellationToken = default)
        {
            Llamadas.Add($"bloquear:{tenantId}");
            return Task.CompletedTask;
        }

        public Task<bool> EsElUltimoAdministradorAsync(Guid tenantId, Guid usuarioId, CancellationToken cancellationToken = default)
        {
            Llamadas.Add($"esUltimo:{tenantId}:{usuarioId}");
            return Task.FromResult(!hayOtro);
        }
    }

    private sealed class ActorConRolesDistintos(string rolOrigen, string rolEfectivo) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Actor);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>(rolOrigen);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(rolEfectivo);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(OtroTenant);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    private sealed class OperaPorAsignacionFija(bool operaPorAsignacion) : IEncargoDeAdministracionActual
    {
        public Task<Guid?> EncargoQueElevaAsync() => Task.FromResult<Guid?>(null);

        public Guid? EncargoDeLaUltimaResolucion(Guid asignacionOperacionId) => null;

        public Task<Guid?> EncargoPlenoAsync() => Task.FromResult<Guid?>(null);

        public bool EncargoPlenoDeLaUltimaResolucion(Guid asignacionOperacionId) => false;

        public Task<bool> OperaPorAsignacionDeOperacionAsync() => Task.FromResult(operaPorAsignacion);
    }

    private static CrearUsuarioCommandHandler NuevoAlta(
        IGestionCuentasUsuario puerto, ICurrentUserService actor, ITenantActual tenant,
        CatalogoIncorporacionCarteraFalso? catalogo = null, TransaccionDeComandoFalsa? transaccion = null,
        AsignacionAutomaticaInerte? automatica = null,
        CaeManager.Application.Tests.Comercial.OutboundCerradoTenantTecFijo? outbound = null) =>
        new(puerto, actor, tenant, catalogo ?? new CatalogoIncorporacionCarteraFalso(), transaccion ?? new TransaccionDeComandoFalsa(),
            automatica ?? new AsignacionAutomaticaInerte(),
            outbound ?? CaeManager.Application.Tests.Comercial.OutboundCerradoTenantTecFijo.Abierto());

    private static CrearUsuarioCommand Alta(string rol, bool permiso = false, IReadOnlyCollection<Guid>? tenantsCartera = null) =>
        new("nueva@x.test", "Nueva", rol, null, null, permiso, tenantsCartera);

    private static readonly Guid VersionLeida = Guid.NewGuid();

    private static EditarUsuarioCommand Edicion(string rol, bool permiso = false) =>
        new(Cuenta, "Nombre", rol, null, null, permiso, VersionLeida);

    private static CuentaUsuario CuentaPropia(string? rol, bool pendiente = false, Guid? id = null) =>
        new(id ?? Cuenta, "c@x.test", "C", true, rol is null ? [] : [rol], pendiente, true, false, VersionLeida);

    [Fact]
    public async Task La_ficha_solo_consulta_la_concesion_bajo_peticion_y_para_una_cuenta_propia()
    {
        var cuentas = new GestionCuentasFalsa { [Cuenta] = CuentaPropia("GestorCae") };
        var autoridad = new AutoridadPermiso();
        var handler = new ObtenerCuentaUsuarioQueryHandler(cuentas, ActorCon("Administrador"), autoridad);
        var consulta = new ObtenerCuentaUsuarioQuery(Cuenta);
        (await handler.Handle(consulta, default)).Valor.PermisoDerechos.Should().BeNull();
        autoridad.Lecturas.Should().BeEmpty();

        var explicita = consulta with { IncluirPermisoDerechos = true };
        (await handler.Handle(explicita, default)).Valor.PermisoDerechos.Should().Be(autoridad.Permiso);
        autoridad.Lecturas.Should().Equal(Cuenta);
        cuentas[Cuenta] = CuentaPropia("GestorCae") with { EsPropiaDelTenantActual = false };
        (await handler.Handle(explicita, default)).Error.Should().Be(AutoridadSobreCuentas.NoEncontrado);
        autoridad.Lecturas.Should().Equal(Cuenta);
    }

    private sealed class AutoridadPermiso : IAutoridadCapacidadesTenant
    {
        public PermisoDerechosDto Permiso { get; } = new(Guid.NewGuid(), false);
        public List<Guid> Lecturas { get; } = [];
        public Task<PermisoDerechosDto?> ConsultarPermisoDerechosAsync(Guid usuarioId, CancellationToken cancellationToken)
        {
            Lecturas.Add(usuarioId);
            return Task.FromResult<PermisoDerechosDto?>(Permiso);
        }

        public Task<bool> EsAdministradorDelTenantPropietarioAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> TieneCapacidadAsync(CapacidadTenant capacidad, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class TenantFijo(Guid tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }

    private sealed class GestionCuentasFalsa : IGestionCuentasUsuario
    {
        private readonly Dictionary<Guid, CuentaUsuario> _cuentas = [];

        public CuentaUsuario this[Guid id] { set => _cuentas[id] = value; }

        public bool ConVinculoOperativo { get; init; }
        public List<string> Escrituras { get; } = [];
        public List<Guid> Lecturas { get; } = [];
        public List<NuevaCuentaUsuario> Creadas { get; } = [];
        public List<DatosCuentaUsuario> Datos { get; } = [];
        public List<string> CambiosDeRol { get; } = [];

        public Task<CuentaUsuario?> ObtenerAsync(Guid usuarioId, CancellationToken cancellationToken = default)
        {
            Lecturas.Add(usuarioId);
            return Task.FromResult(_cuentas.GetValueOrDefault(usuarioId));
        }

        public Task<bool> EsPropiaDelTenantActualAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_cuentas.TryGetValue(usuarioId, out var c) && c.EsPropiaDelTenantActual);

        /// <summary>Lo que responde cada consulta de vínculo, en orden; tras la última, <see cref="ConVinculoOperativo"/>.</summary>
        public Queue<bool> VinculosPorConsulta { get; init; } = new();

        /// <summary>Si se indica, cada consulta de vínculo deja aquí su rastro.</summary>
        public List<string>? Eventos { get; init; }

        public Task<bool> TieneVinculoOperativoAsync(Guid usuarioId, CancellationToken cancellationToken = default)
        {
            Eventos?.Add("leer-vinculo");
            return Task.FromResult(VinculosPorConsulta.TryDequeue(out var vinculo) ? vinculo : ConVinculoOperativo);
        }

        public Task<Result<CuentaCreada>> CrearAsync(NuevaCuentaUsuario cuenta, CancellationToken cancellationToken = default)
        {
            var id = Guid.NewGuid();
            Creadas.Add(cuenta);
            Escrituras.Add($"crear:{id}");
            return Task.FromResult(Result.Exito(new CuentaCreada(id, VersionLeida)));
        }

        public bool FallarAlAsignarRol { get; init; }

        public Task<Result> AsignarRolAsync(Guid usuarioId, string rol, Guid version, CancellationToken cancellationToken = default)
        {
            Escrituras.Add($"rol:{usuarioId}:{rol}");
            return Task.FromResult(FallarAlAsignarRol
                ? Result.Fallo(Error.Crear("Usuarios.FalloAlAsignarRol", "rol"))
                : Result.Exito());
        }

        public Task<Result<Guid>> ActualizarDatosAsync(Guid usuarioId, DatosCuentaUsuario datos, Guid version, CancellationToken cancellationToken = default)
        {
            Eventos?.Add("datos");
            Datos.Add(datos);
            Escrituras.Add($"datos:{usuarioId}");
            return Task.FromResult(Result.Exito(Guid.NewGuid()));
        }

        public Task<ResultadoCambioRol> CambiarRolAsync(Guid usuarioId, string rolNuevo, Guid version, CancellationToken cancellationToken = default)
        {
            Eventos?.Add("rol");
            CambiosDeRol.Add(rolNuevo);
            Escrituras.Add($"cambiarRol:{usuarioId}:{rolNuevo}");
            return Task.FromResult(new ResultadoCambioRol(DesenlaceCambioRol.Cambiado));
        }

        public Task<Result> CambiarActivacionAsync(Guid usuarioId, bool activar, CancellationToken cancellationToken = default)
        {
            Escrituras.Add($"activacion:{usuarioId}:{activar}");
            return Task.FromResult(Result.Exito());
        }

        public Task<Result> LevantarBloqueoTemporalAsync(Guid usuarioId, CancellationToken cancellationToken = default)
        {
            Escrituras.Add($"desbloquear:{usuarioId}");
            return Task.FromResult(Result.Exito());
        }

        public Task<Result> EliminarAsync(Guid usuarioId, Guid version, CancellationToken cancellationToken = default)
        {
            Escrituras.Add($"eliminar:{usuarioId}");
            return Task.FromResult(Result.Exito());
        }

        public Task<Result<ActivacionEmitida>> GenerarTokenActivacionAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Token());

        /// <summary>Lo que responde la emisión del enlace; puede devolver un fallo o lanzar.</summary>
        public Func<Result<ActivacionEmitida>> Token { get; set; } =
            () => Result.Exito(new ActivacionEmitida("token", VersionLeida, Guid.NewGuid()));

        /// <summary>Simula que la persona se activó entre la comprobación del Command y la escritura.</summary>
        public bool SeActivaAntesDeCorregir { get; init; }

        public Task<Result<string>> CorregirCorreoPendienteAsync(
            Guid usuarioId, string correoNuevo, CancellationToken cancellationToken = default)
        {
            if (SeActivaAntesDeCorregir)
                return Task.FromResult(Result.Fallo<string>(AutoridadSobreCuentas.YaNoPendiente));

            Escrituras.Add($"corregirCorreo:{usuarioId}:{correoNuevo}");
            return Task.FromResult(Result.Exito("token-nuevo"));
        }
    }
}
