using CaeManager.Application.CapacidadesTenant;
using CaeManager.Application.CapacidadesTenant.Commands.ConcederCapacidadTenant;
using CaeManager.Application.CapacidadesTenant.Commands.RevocarCapacidadTenant;
using CaeManager.Application.Common;
using CaeManager.Application.DerechosInteresado;
using CaeManager.Application.DerechosInteresado.Commands.RegistrarSolicitudDerechoInteresado;
using CaeManager.Application.DerechosInteresado.Commands.TramitarSolicitudDerechoInteresado;
using CaeManager.Application.DerechosInteresado.Queries;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Trabajadores;
using CaeManager.Domain.Common;
using CaeManager.Domain.DerechosInteresado;
using CaeManager.Domain.Plataforma;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;

namespace CaeManager.Application.Tests.DerechosInteresado;

/// <summary>
/// Quién registra y quién resuelve una solicitud de derechos del interesado (#2002, decisión D-3 del 2026-11-15):
/// registra cualquier cuenta con escritura, también un Gestor CAE de un Operador CAE externo; tramitan y resuelven
/// solo el Administrador del Tenant propietario y las cuentas del propio Tenant con la capacidad «Derechos del
/// interesado», que concede y revoca él. La RLS de las dos tablas la fija IntegrationTests.
/// </summary>
public class SolicitudDerechoInteresadoAutorizacionTests
{
    private static readonly Guid TenantPropietario = Guid.NewGuid();
    private static readonly Guid TenantOperadorExterno = Guid.NewGuid();
    private static readonly Guid Administrador = Guid.NewGuid();
    private static readonly Guid Coordinadora = Guid.NewGuid();
    private static readonly Guid GestoraExterna = Guid.NewGuid();

    // ── Quién resuelve ────────────────────────────────────────────────────────

    [Fact]
    public async Task El_Administrador_del_Tenant_propietario_tramita_y_resuelve_la_solicitud()
    {
        var mundo = new Mundo();
        var autoridad = mundo.Autoridad(Administrador, "Administrador", TenantPropietario, administradorEnBase: true);

        var resultados = await mundo.RecorrerHastaResolver(autoridad, Administrador);

        resultados.Should().AllSatisfy(r => r.EsExitoso.Should().BeTrue());
        mundo.Solicitud.Estado.Should().Be(EstadoSolicitudDerecho.Resuelta);
        mundo.Solicitud.CerradaPorUsuarioId.Should().Be(Administrador, "el actor de cada paso es el actor real");
    }

    [Fact]
    public async Task Una_cuenta_del_Tenant_con_la_capacidad_vigente_tramita_y_resuelve()
    {
        var mundo = new Mundo();
        mundo.Concesiones.Agregar(ConcesionCapacidadTenant.Conceder(
            Coordinadora, CapacidadTenant.DerechosDelInteresado, Administrador, DateTime.UtcNow));
        var autoridad = mundo.Autoridad(Coordinadora, "CoordinadorCae", TenantPropietario);

        var resultados = await mundo.RecorrerHastaResolver(autoridad, Coordinadora);

        resultados.Should().AllSatisfy(r => r.EsExitoso.Should().BeTrue());
        mundo.Solicitud.Estado.Should().Be(EstadoSolicitudDerecho.Resuelta);
    }

    [Fact]
    public async Task Direccion_CAE_sin_la_capacidad_no_resuelve()
    {
        var mundo = new Mundo();
        var autoridad = mundo.Autoridad(Coordinadora, "DireccionCae", TenantPropietario);

        var resultado = await mundo.Verificar(autoridad, Coordinadora);

        resultado.Error.Should().Be(ErroresDerechosInteresado.SinCapacidad);
        mundo.Solicitud.Estado.Should().Be(EstadoSolicitudDerecho.Recibida);
        mundo.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task La_lista_y_la_ficha_solo_las_lee_quien_tiene_la_capacidad()
    {
        var mundo = new Mundo();
        var conCapacidad = new SolicitudesDerechoInteresadoQueryHandler(
            mundo.Autoridad(Administrador, "Administrador", TenantPropietario, administradorEnBase: true), mundo.Solicitudes);
        var sinCapacidad = new SolicitudesDerechoInteresadoQueryHandler(
            mundo.Autoridad(Coordinadora, "DireccionCae", TenantPropietario), mundo.Solicitudes);

        (await conCapacidad.Handle(new ListarSolicitudesDerechoInteresadoQuery(), default)).Filas
            .Should().ContainSingle(s => s.Id == mundo.Solicitud.Id);
        (await conCapacidad.Handle(new ObtenerSolicitudDerechoInteresadoQuery(mundo.Solicitud.Id), default))
            .Should().NotBeNull();
        (await sinCapacidad.Handle(new ListarSolicitudesDerechoInteresadoQuery(), default)).Filas.Should().BeEmpty();
        (await sinCapacidad.Handle(new ObtenerSolicitudDerechoInteresadoQuery(mundo.Solicitud.Id), default))
            .Should().BeNull("sin la capacidad la ficha no existe para quien la pide");
    }

    [Fact]
    public async Task Una_cuenta_con_la_capacidad_revocada_no_resuelve()
    {
        var mundo = new Mundo();
        var concesion = ConcesionCapacidadTenant.Conceder(
            Coordinadora, CapacidadTenant.DerechosDelInteresado, Administrador, DateTime.UtcNow.AddDays(-3));
        mundo.Concesiones.Agregar(concesion);
        var autoridadDeLaCoordinadora = mundo.Autoridad(Coordinadora, "CoordinadorCae", TenantPropietario);
        (await mundo.Verificar(autoridadDeLaCoordinadora, Coordinadora)).EsExitoso.Should().BeTrue("antes de revocar la tiene");

        var revocar = await new RevocarCapacidadTenantCommandHandler(
                mundo.Autoridad(Administrador, "Administrador", TenantPropietario, administradorEnBase: true),
                new ActorFijo(Normal(Administrador)), mundo.Concesiones, mundo.UnitOfWork, mundo.Reloj)
            .Handle(new RevocarCapacidadTenantCommand(Coordinadora, CapacidadTenant.DerechosDelInteresado, concesion.Id), default);
        revocar.EsExitoso.Should().BeTrue();
        concesion.RevocadaPorUsuarioId.Should().Be(Administrador);

        var resultado = await mundo.Iniciar(autoridadDeLaCoordinadora, Coordinadora);

        resultado.Error.Should().Be(ErroresDerechosInteresado.SinCapacidad);
        mundo.Solicitud.Estado.Should().Be(EstadoSolicitudDerecho.IdentidadVerificada);
    }

    [Fact]
    public async Task G2_El_Administrador_de_otro_Tenant_no_lee_la_lista_ni_la_ficha_del_interesado()
    {
        var mundo = new Mundo();
        SolicitudesDerechoInteresadoQueryHandler Consultas(Guid origen) => new(
            mundo.Autoridad(Administrador, "Administrador", origen, administradorEnBase: true), mundo.Solicitudes);

        var propias = Consultas(TenantPropietario);
        var ajenas = Consultas(TenantOperadorExterno);
        var lista = new ListarSolicitudesDerechoInteresadoQuery();
        var ficha = new ObtenerSolicitudDerechoInteresadoQuery(mundo.Solicitud.Id);

        (await propias.Handle(lista, default)).Filas.Should().ContainSingle().Which.Id.Should().Be(mundo.Solicitud.Id);
        (await propias.Handle(ficha, default)).Should().NotBeNull();
        (await ajenas.Handle(lista, default)).Filas.Should().BeEmpty();
        (await ajenas.Handle(ficha, default)).Should().BeNull();
    }

    [Fact]
    public async Task G2_Solo_el_Administrador_del_Tenant_propietario_puede_avanzar_cada_paso_con_este_rol()
    {
        var mundo = new Mundo();
        // El repositorio devuelve la misma solicitud en ambos casos. Solo varía el Tenant de origen.
        TramitarSolicitudDerechoInteresadoCommandHandler Tramites(Guid origen) => new(
            mundo.Autoridad(Administrador, "Administrador", origen, administradorEnBase: true),
            new ActorFijo(Normal(Administrador)), mundo.Solicitudes, mundo.UnitOfWork, mundo.Reloj);
        var propio = Tramites(TenantPropietario);
        var ajeno = Tramites(TenantOperadorExterno);
        var id = mundo.Solicitud.Id;

        async Task ComprobarPaso(Func<TramitarSolicitudDerechoInteresadoCommandHandler, Task<Result>> ejecutar)
        {
            var guardados = mundo.UnitOfWork.VecesGuardado;
            var estado = mundo.Solicitud.Estado;
            var plazo = mundo.Solicitud.PlazoVencimiento;
            (await ejecutar(ajeno)).Error.Should().Be(ErroresDerechosInteresado.SinCapacidad);
            mundo.UnitOfWork.VecesGuardado.Should().Be(guardados);
            mundo.Solicitud.Estado.Should().Be(estado);
            mundo.Solicitud.PlazoVencimiento.Should().Be(plazo);

            (await ejecutar(propio)).EsExitoso.Should().BeTrue();
            mundo.UnitOfWork.VecesGuardado.Should().Be(guardados + 1);
        }

        await ComprobarPaso(h => h.Handle(new VerificarIdentidadSolicitudDerechoCommand(id, mundo.Solicitud.Version), default));
        mundo.Solicitud.Estado.Should().Be(EstadoSolicitudDerecho.IdentidadVerificada);
        var nuevoPlazo = mundo.Solicitud.PlazoOrdinario.AddDays(10);
        await ComprobarPaso(h => h.Handle(new ProrrogarSolicitudDerechoCommand(id, nuevoPlazo, "Complejidad.", mundo.Solicitud.Version), default));
        mundo.Solicitud.PlazoVencimiento.Should().Be(nuevoPlazo);
        await ComprobarPaso(h => h.Handle(new IniciarTramitacionSolicitudDerechoCommand(id, mundo.Solicitud.Version), default));
        mundo.Solicitud.Estado.Should().Be(EstadoSolicitudDerecho.EnCurso);
        await ComprobarPaso(h => h.Handle(new ResolverSolicitudDerechoCommand(id, "Hecho.", mundo.Solicitud.Version), default));
        mundo.Solicitud.Estado.Should().Be(EstadoSolicitudDerecho.Resuelta);
    }

    [Fact]
    public async Task Un_Administrador_en_contexto_cruzado_no_resuelve()
    {
        var mundo = new Mundo();
        // Todo lo demás le daría paso (rol Administrador, «Administrador en base», vía normal): solo cambia que su
        // Tenant de origen no es el actual.
        var autoridad = mundo.Autoridad(Administrador, "Administrador", TenantOperadorExterno, administradorEnBase: true);

        (await mundo.Verificar(autoridad, Administrador)).Error.Should().Be(ErroresDerechosInteresado.SinCapacidad);
        (await mundo.Denegar(autoridad, Administrador)).Error.Should().Be(ErroresDerechosInteresado.SinCapacidad);
        mundo.Solicitud.Estado.Should().Be(EstadoSolicitudDerecho.Recibida);
    }

    [Fact]
    public async Task El_Gestor_CAE_del_Operador_CAE_externo_registra_pero_no_resuelve_ni_con_una_concesion_en_la_tabla()
    {
        var mundo = new Mundo();
        var registro = await mundo.Registrar(GestoraExterna, trabajadorId: null);
        registro.EsExitoso.Should().BeTrue("registrar es de cualquier cuenta con escritura");
        mundo.Solicitudes.Agregadas.Should().ContainSingle().Which.RegistradaPorUsuarioId.Should().Be(GestoraExterna);

        // Ni una concesión escrita a mano en la tabla le abre la tramitación: el contexto cruzado cierra antes.
        mundo.Concesiones.Agregar(ConcesionCapacidadTenant.Conceder(
            GestoraExterna, CapacidadTenant.DerechosDelInteresado, Administrador, DateTime.UtcNow));
        var autoridad = mundo.Autoridad(GestoraExterna, "GestorCae", TenantOperadorExterno,
            actor: new ActorAuditoria(GestoraExterna, null, TipoViaAcceso.OperacionDelegada, Guid.NewGuid()));

        (await mundo.Verificar(autoridad, GestoraExterna)).Error.Should().Be(ErroresDerechosInteresado.SinCapacidad);
        (await new SolicitudesDerechoInteresadoQueryHandler(autoridad, mundo.Solicitudes)
            .Handle(new ListarSolicitudesDerechoInteresadoQuery(), default)).Filas.Should().BeEmpty("quien solo registra no lee el registro");
    }

    [Fact]
    public async Task La_capacidad_no_se_concede_a_una_cuenta_de_un_Operador_CAE_externo()
    {
        var mundo = new Mundo();

        var resultado = await mundo.Conceder(
            mundo.Autoridad(Administrador, "Administrador", TenantPropietario, administradorEnBase: true),
            GestoraExterna, tenantDelBeneficiario: TenantOperadorExterno);

        resultado.Error.Should().Be(ErroresCapacidadesTenant.BeneficiarioNoValido);
        mundo.Concesiones.Filas.Should().BeEmpty();
    }

    [Fact]
    public async Task Sesion_Privilegiada_o_impersonacion_no_resuelven_aunque_el_rol_sea_Administrador()
    {
        var mundo = new Mundo();
        var sesion = new SesionPrivilegiadaActiva(
            Guid.NewGuid(), Guid.NewGuid(), TenantPropietario, CapacidadPrivilegio.AdminPlataforma, null);
        var bajoSesion = mundo.Autoridad(Administrador, "Administrador", TenantPropietario, administradorEnBase: true,
            sesion: sesion);
        var impersonando = mundo.Autoridad(Administrador, "Administrador", TenantPropietario, administradorEnBase: true,
            actor: new ActorAuditoria(Guid.NewGuid(), Administrador, TipoViaAcceso.Normal, null));

        (await mundo.Verificar(bajoSesion, Administrador)).Error.Should().Be(ErroresDerechosInteresado.SinCapacidad);
        (await mundo.Verificar(impersonando, Administrador)).Error.Should().Be(ErroresDerechosInteresado.SinCapacidad);
        (await bajoSesion.EsAdministradorDelTenantPropietarioAsync(default)).Should().BeFalse();
        (await impersonando.EsAdministradorDelTenantPropietarioAsync(default)).Should().BeFalse();
    }

    [Theory]
    [InlineData(TipoViaAcceso.OperacionDelegada)]
    [InlineData(TipoViaAcceso.SesionPrivilegiada)]
    public async Task Una_via_de_acceso_que_no_es_la_normal_no_resuelve_aunque_el_origen_sea_el_Tenant(TipoViaAcceso via)
    {
        // Solo cambia la vía: mismo usuario como actor real, sin usuario simulado, sin Sesión Privilegiada activa y con
        // Tenant de origen igual al Tenant actual. Lo único que cierra es la comprobación de la vía.
        var mundo = new Mundo();
        var autoridad = mundo.Autoridad(Administrador, "Administrador", TenantPropietario, administradorEnBase: true,
            actor: new ActorAuditoria(Administrador, null, via, null));

        (await autoridad.TieneCapacidadAsync(CapacidadTenant.DerechosDelInteresado, default)).Should().BeFalse();
        (await autoridad.EsAdministradorDelTenantPropietarioAsync(default)).Should().BeFalse();
    }

    [Fact]
    public async Task Un_actor_real_distinto_del_usuario_de_la_sesion_no_resuelve()
    {
        // Solo cambia el actor real: vía normal, sin usuario simulado y con origen igual al Tenant actual.
        var mundo = new Mundo();
        var autoridad = mundo.Autoridad(Administrador, "Administrador", TenantPropietario, administradorEnBase: true,
            actor: new ActorAuditoria(Guid.NewGuid(), null, TipoViaAcceso.Normal, null));

        (await autoridad.TieneCapacidadAsync(CapacidadTenant.DerechosDelInteresado, default)).Should().BeFalse();
        (await autoridad.EsAdministradorDelTenantPropietarioAsync(default)).Should().BeFalse();
    }

    [Fact]
    public async Task Sin_Tenant_actual_o_sin_rol_efectivo_falla_cerrado()
    {
        var mundo = new Mundo();

        (await mundo.Autoridad(Administrador, "Administrador", TenantPropietario, administradorEnBase: true, conTenantActual: false)
            .TieneCapacidadAsync(CapacidadTenant.DerechosDelInteresado, default)).Should().BeFalse();
        (await mundo.Autoridad(Administrador, null, TenantPropietario, administradorEnBase: true)
            .TieneCapacidadAsync(CapacidadTenant.DerechosDelInteresado, default)).Should().BeFalse();
        (await mundo.Autoridad(Administrador, "Administrador", null, administradorEnBase: true)
            .TieneCapacidadAsync(CapacidadTenant.DerechosDelInteresado, default)).Should().BeFalse("sin Tenant de origen no se sabe si el contexto es cruzado");
    }

    [Fact]
    public async Task Rol_Administrador_en_la_sesion_sin_serlo_en_la_base_no_resuelve()
    {
        var mundo = new Mundo();

        var autoridad = mundo.Autoridad(Administrador, "Administrador", TenantPropietario, administradorEnBase: false);

        (await mundo.Verificar(autoridad, Administrador)).Error.Should().Be(ErroresDerechosInteresado.SinCapacidad);
    }

    [Fact]
    public async Task Con_la_concesion_vigente_pero_la_cuenta_desactivada_o_de_solo_lectura_no_resuelve()
    {
        var mundo = new Mundo();
        mundo.Concesiones.Agregar(ConcesionCapacidadTenant.Conceder(
            Coordinadora, CapacidadTenant.DerechosDelInteresado, Administrador, DateTime.UtcNow));

        var desactivada = mundo.Autoridad(Coordinadora, "CoordinadorCae", TenantPropietario, cuentaActiva: false);
        var consulta = mundo.Autoridad(Coordinadora, "Consulta", TenantPropietario);

        (await mundo.Verificar(desactivada, Coordinadora)).Error.Should().Be(ErroresDerechosInteresado.SinCapacidad);
        (await mundo.Verificar(consulta, Coordinadora)).Error.Should().Be(ErroresDerechosInteresado.SinCapacidad);
    }

    // ── Conceder y revocar ───────────────────────────────────────────────────

    [Fact]
    public async Task El_estado_del_permiso_exige_Administrador_propio_y_cuenta_del_mismo_Tenant()
    {
        var mundo = new Mundo();
        Task<PermisoDerechosDto?> Leer(bool admin, Guid origen, bool activa = true) =>
            mundo.Autoridad(Administrador, "Administrador", TenantPropietario,
                administradorEnBase: admin, cuentaActiva: activa, tenantDeCuenta: origen)
                .ConsultarPermisoDerechosAsync(Coordinadora, default);

        var propia = mundo.Autoridad(Administrador, "Administrador", TenantPropietario,
            administradorEnBase: true, tenantDeCuenta: TenantPropietario);
        (await propia.ConsultarPermisoDerechosAsync(Guid.Empty, default)).Should().BeNull();
        (await Leer(false, TenantPropietario)).Should().BeNull();
        (await Leer(true, TenantOperadorExterno)).Should().BeNull();
        (await Leer(true, TenantPropietario)).Should().Be(new PermisoDerechosDto(null, true));
        (await Leer(true, TenantPropietario, false)).Should().Be(new PermisoDerechosDto(null, false));

        mundo.Concesiones.Agregar(ConcesionCapacidadTenant.Conceder(
            Coordinadora, CapacidadTenant.DerechosDelInteresado, Administrador, mundo.Reloj.GetUtcNow().UtcDateTime));
        (await Leer(true, TenantPropietario)).Should().Be(new PermisoDerechosDto(mundo.Concesiones.Filas.Single().Id, false));
        (await Leer(true, TenantPropietario, false)).Should().Be(new PermisoDerechosDto(mundo.Concesiones.Filas.Single().Id, false));
    }

    [Fact]
    public async Task Confirmar_una_concesion_anterior_no_revoca_la_que_la_sustituyo()
    {
        var mundo = new Mundo();
        var admin = mundo.Autoridad(Administrador, "Administrador", TenantPropietario, administradorEnBase: true);
        var anterior = ConcesionCapacidadTenant.Conceder(
            Coordinadora, CapacidadTenant.DerechosDelInteresado, Administrador, mundo.Reloj.GetUtcNow().UtcDateTime.AddDays(-1));
        anterior.Revocar(Administrador, mundo.Reloj.GetUtcNow().UtcDateTime);
        mundo.Concesiones.Agregar(anterior);
        (await mundo.Conceder(admin, Coordinadora, TenantPropietario)).EsExitoso.Should().BeTrue();
        var resultado = await new RevocarCapacidadTenantCommandHandler(
            admin, new ActorFijo(Normal(Administrador)), mundo.Concesiones, mundo.UnitOfWork, mundo.Reloj)
            .Handle(new RevocarCapacidadTenantCommand(Coordinadora, CapacidadTenant.DerechosDelInteresado, anterior.Id), default);
        resultado.Error.Should().Be(ErroresCapacidadesTenant.NoVigente);
        mundo.Concesiones.Filas.Last().EstaVigente.Should().BeTrue();
        mundo.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task El_Administrador_concede_la_capacidad_a_una_cuenta_de_su_Tenant_con_el_actor_real()
    {
        var mundo = new Mundo();

        var resultado = await mundo.Conceder(
            mundo.Autoridad(Administrador, "Administrador", TenantPropietario, administradorEnBase: true),
            Coordinadora, tenantDelBeneficiario: TenantPropietario);

        resultado.EsExitoso.Should().BeTrue();
        var fila = mundo.Concesiones.Filas.Should().ContainSingle().Subject;
        fila.UsuarioId.Should().Be(Coordinadora);
        fila.ConcedidaPorUsuarioId.Should().Be(Administrador);
        fila.EstaVigente.Should().BeTrue();
    }

    [Fact]
    public async Task Quien_no_es_el_Administrador_del_Tenant_propietario_no_concede_ni_revoca()
    {
        var mundo = new Mundo();
        mundo.Concesiones.Agregar(ConcesionCapacidadTenant.Conceder(
            Coordinadora, CapacidadTenant.DerechosDelInteresado, Administrador, DateTime.UtcNow));
        // Dirección CAE con la capacidad: la ejerce, pero no la reparte.
        var direccion = mundo.Autoridad(Coordinadora, "DireccionCae", TenantPropietario);
        var cruzado = mundo.Autoridad(Administrador, "Administrador", TenantOperadorExterno, administradorEnBase: true);

        (await mundo.Conceder(direccion, Guid.NewGuid(), TenantPropietario)).Error
            .Should().Be(ErroresCapacidadesTenant.SoloAdministradorDelTenant);
        (await mundo.Conceder(cruzado, Guid.NewGuid(), TenantPropietario)).Error
            .Should().Be(ErroresCapacidadesTenant.SoloAdministradorDelTenant);
        (await new RevocarCapacidadTenantCommandHandler(direccion, new ActorFijo(Normal(Coordinadora)), mundo.Concesiones, mundo.UnitOfWork, mundo.Reloj)
            .Handle(new RevocarCapacidadTenantCommand(Coordinadora, CapacidadTenant.DerechosDelInteresado, mundo.Concesiones.Filas.Single().Id), default))
            .Error.Should().Be(ErroresCapacidadesTenant.SoloAdministradorDelTenant);
        mundo.Concesiones.Filas.Should().ContainSingle().Which.EstaVigente.Should().BeTrue();
    }

    [Fact]
    public async Task No_se_concede_dos_veces_ni_a_una_cuenta_de_solo_lectura_y_no_se_revoca_lo_que_no_esta_vigente()
    {
        var mundo = new Mundo();
        var admin = mundo.Autoridad(Administrador, "Administrador", TenantPropietario, administradorEnBase: true);

        (await mundo.Conceder(admin, Coordinadora, TenantPropietario)).EsExitoso.Should().BeTrue();
        (await mundo.Conceder(admin, Coordinadora, TenantPropietario)).Error.Should().Be(ErroresCapacidadesTenant.YaConcedida);
        (await mundo.Conceder(admin, Guid.NewGuid(), TenantPropietario, cuentaConEscritura: false)).Error
            .Should().Be(ErroresCapacidadesTenant.BeneficiarioNoValido);
        (await new RevocarCapacidadTenantCommandHandler(admin, new ActorFijo(Normal(Administrador)), mundo.Concesiones, mundo.UnitOfWork, mundo.Reloj)
            .Handle(new RevocarCapacidadTenantCommand(Guid.NewGuid(), CapacidadTenant.DerechosDelInteresado, Guid.NewGuid()), default))
            .Error.Should().Be(ErroresCapacidadesTenant.NoVigente);
    }

    // ── Registrar ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Registrar_con_un_Trabajador_fuera_de_la_cartera_se_rechaza_como_no_encontrado()
    {
        var mundo = new Mundo();
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Paula", "Campos", "12345678Z");
        mundo.Trabajadores.Agregar(trabajador);

        var fuera = await mundo.Registrar(GestoraExterna, trabajador.Id,
            new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: []));
        var dentro = await mundo.Registrar(GestoraExterna, trabajador.Id,
            new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [trabajador.Id]));
        var inexistente = await mundo.Registrar(GestoraExterna, Guid.NewGuid());

        fuera.Error.Should().Be(ErroresDerechosInteresado.TrabajadorNoEncontrado);
        inexistente.Error.Should().Be(ErroresDerechosInteresado.TrabajadorNoEncontrado);
        dentro.EsExitoso.Should().BeTrue();
        mundo.Solicitudes.Agregadas.Should().ContainSingle().Which.TrabajadorId.Should().Be(trabajador.Id);
    }

    [Fact]
    public void El_validador_del_registro_rechaza_fecha_futura_nombre_vacio_y_valores_desconocidos()
    {
        // 5-mar-2030 a las 23:30 UTC ya es el 6-mar en Madrid: «hoy» es el día de negocio del reloj inyectado. El
        // reloj va años por delante del real para que un validador que leyera el del sistema rechazara el caso válido.
        var reloj = new RelojFijo(new DateTimeOffset(2030, 3, 5, 23, 30, 0, TimeSpan.Zero));
        var validador = new RegistrarSolicitudDerechoInteresadoCommandValidator(reloj);
        var valido = new RegistrarSolicitudDerechoInteresadoCommand(
            TipoDerechoInteresado.Acceso, CanalEntradaSolicitudDerecho.CorreoPostal, new DateOnly(2030, 3, 6), "Paula", null, null);

        validador.Validate(valido).IsValid.Should().BeTrue();
        validador.Validate(valido with { FechaRecepcion = new DateOnly(2030, 3, 7) }).IsValid.Should().BeFalse();
        validador.Validate(valido with { NombreInteresado = "  " }).IsValid.Should().BeFalse();
        validador.Validate(valido with { Tipo = (TipoDerechoInteresado)99 }).IsValid.Should().BeFalse();
        validador.Validate(valido with { Canal = (CanalEntradaSolicitudDerecho)99 }).IsValid.Should().BeFalse();
        validador.Validate(valido with { TrabajadorId = Guid.Empty }).IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task Un_paso_que_el_dominio_no_permite_devuelve_error_sin_guardar()
    {
        var mundo = new Mundo();
        var autoridad = mundo.Autoridad(Administrador, "Administrador", TenantPropietario, administradorEnBase: true);

        var resolverSinVerificar = await new TramitarSolicitudDerechoInteresadoCommandHandler(
                autoridad, new ActorFijo(Normal(Administrador)), mundo.Solicitudes, mundo.UnitOfWork, mundo.Reloj)
            .Handle(new ResolverSolicitudDerechoCommand(mundo.Solicitud.Id, null, mundo.Solicitud.Version), default);
        var otraSolicitud = await new TramitarSolicitudDerechoInteresadoCommandHandler(
                autoridad, new ActorFijo(Normal(Administrador)), mundo.Solicitudes, mundo.UnitOfWork, mundo.Reloj)
            .Handle(new VerificarIdentidadSolicitudDerechoCommand(Guid.NewGuid(), Guid.NewGuid()), default);

        resolverSinVerificar.Error!.Codigo.Should().Be("SolicitudDerecho.PasoNoPermitido");
        otraSolicitud.Error.Should().Be(ErroresDerechosInteresado.NoEncontrada);
        mundo.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ningun_paso_modifica_ni_guarda_una_ficha_con_version_distinta_o_vacia(bool vacia)
    {
        var mundo = new Mundo();
        var autoridad = mundo.Autoridad(Administrador, "Administrador", TenantPropietario, administradorEnBase: true);
        var handler = new TramitarSolicitudDerechoInteresadoCommandHandler(
            autoridad, new ActorFijo(Normal(Administrador)), mundo.Solicitudes, mundo.UnitOfWork, mundo.Reloj);
        var s = mundo.Solicitud;
        var version = vacia ? Guid.Empty : Guid.NewGuid();
        var ahora = mundo.Reloj.GetUtcNow().UtcDateTime;

        async Task Comprobar(Func<Task<Result>> ejecutar)
        {
            var antes = SolicitudDerechoInteresadoDto.Desde(s);
            (await ejecutar()).Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
            SolicitudDerechoInteresadoDto.Desde(s).Should().Be(antes);
            mundo.UnitOfWork.VecesGuardado.Should().Be(0);
        }

        // Cada paso sería válido sobre la versión actual.
        await Comprobar(() => handler.Handle(new VerificarIdentidadSolicitudDerechoCommand(s.Id, version), default));
        await Comprobar(() => handler.Handle(new DenegarSolicitudDerechoCommand(s.Id, "Motivo.", version), default));
        await Comprobar(() => handler.Handle(new ProrrogarSolicitudDerechoCommand(
            s.Id, s.PlazoOrdinario.AddDays(1), "Complejidad.", version), default));
        s.VerificarIdentidad(Administrador, ahora);
        await Comprobar(() => handler.Handle(new IniciarTramitacionSolicitudDerechoCommand(s.Id, version), default));
        s.IniciarTramitacion(Administrador, ahora);
        await Comprobar(() => handler.Handle(new ResolverSolicitudDerechoCommand(s.Id, null, version), default));
    }

    // ── Plazo con el reloj inyectado ─────────────────────────────────────────

    [Theory]
    [InlineData(22, 59, true)]
    [InlineData(23, 0, false)]
    public async Task La_prorroga_se_admite_hasta_el_dia_del_plazo_ordinario_segun_el_reloj_inyectado(
        int hora, int minuto, bool admitida)
    {
        // El plazo ordinario es el 16-dic-2026; el 16-dic a las 23:00 UTC ya es el 17-dic en Madrid (CET, UTC+1).
        var mundo = new Mundo();
        mundo.Solicitud.PlazoOrdinario.Should().Be(new DateOnly(2026, 12, 16), "control del borde");
        mundo.Reloj.Ahora = new DateTimeOffset(2026, 12, 16, hora, minuto, 0, TimeSpan.Zero);
        var autoridad = mundo.Autoridad(Administrador, "Administrador", TenantPropietario, administradorEnBase: true);

        var resultado = await new TramitarSolicitudDerechoInteresadoCommandHandler(
                autoridad, new ActorFijo(Normal(Administrador)), mundo.Solicitudes, mundo.UnitOfWork, mundo.Reloj)
            .Handle(new ProrrogarSolicitudDerechoCommand(
                mundo.Solicitud.Id, new DateOnly(2027, 1, 31), "Complejidad.", mundo.Solicitud.Version), default);

        if (admitida)
        {
            resultado.EsExitoso.Should().BeTrue();
            mundo.Solicitud.PlazoVencimiento.Should().Be(new DateOnly(2027, 1, 31));
            mundo.Solicitud.ProrrogadaEnUtc.Should().Be(mundo.Reloj.Ahora.UtcDateTime, "el instante del paso es el del reloj");
            mundo.UnitOfWork.VecesGuardado.Should().Be(1);
        }
        else
        {
            resultado.Error!.Codigo.Should().Be("SolicitudDerecho.PasoNoPermitido");
            mundo.Solicitud.EstaProrrogada.Should().BeFalse();
            mundo.UnitOfWork.VecesGuardado.Should().Be(0);
        }
    }

    [Fact]
    public async Task Registrar_y_conceder_toman_el_instante_y_el_dia_del_reloj_inyectado()
    {
        var mundo = new Mundo();
        // Un reloj años por delante del real: si el handler leyera el reloj del sistema, la recepción quedaría en el
        // futuro y el dominio la rechazaría.
        mundo.Reloj.Ahora = new DateTimeOffset(2030, 3, 5, 8, 15, 0, TimeSpan.Zero);

        (await mundo.Registrar(GestoraExterna, trabajadorId: null)).EsExitoso.Should().BeTrue();
        (await mundo.Conceder(
                mundo.Autoridad(Administrador, "Administrador", TenantPropietario, administradorEnBase: true),
                Coordinadora, tenantDelBeneficiario: TenantPropietario))
            .EsExitoso.Should().BeTrue();

        var registrada = mundo.Solicitudes.Agregadas.Should().ContainSingle().Subject;
        registrada.RegistradaEnUtc.Should().Be(mundo.Reloj.Ahora.UtcDateTime);
        registrada.FechaRecepcion.Should().Be(new DateOnly(2030, 3, 5));
        mundo.Concesiones.Filas.Should().ContainSingle().Which.ConcedidaEnUtc.Should().Be(mundo.Reloj.Ahora.UtcDateTime);
    }

    [Fact]
    public async Task Un_usuario_simulado_cierra_el_paso_aunque_todo_lo_demas_le_diera_acceso()
    {
        // Solo cambia el usuario simulado: el actor real es el usuario de la sesión, vía normal, sin Sesión
        // Privilegiada y con origen igual al Tenant actual. Lo único que cierra es la comprobación de impersonación.
        var mundo = new Mundo();
        var comoSiMismo = mundo.Autoridad(Administrador, "Administrador", TenantPropietario, administradorEnBase: true);
        var simulando = mundo.Autoridad(Administrador, "Administrador", TenantPropietario, administradorEnBase: true,
            actor: new ActorAuditoria(Administrador, Guid.NewGuid(), TipoViaAcceso.Normal, null));

        (await comoSiMismo.TieneCapacidadAsync(CapacidadTenant.DerechosDelInteresado, default)).Should().BeTrue("control");
        (await comoSiMismo.EsAdministradorDelTenantPropietarioAsync(default)).Should().BeTrue("control");
        (await simulando.TieneCapacidadAsync(CapacidadTenant.DerechosDelInteresado, default)).Should().BeFalse();
        (await simulando.EsAdministradorDelTenantPropietarioAsync(default)).Should().BeFalse();
    }

    // ── Arnés ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task El_aviso_sigue_el_plazo_efectivo_en_el_dia_de_negocio_y_desaparece_al_cerrar()
    {
        var mundo = new Mundo();
        var admin = mundo.Autoridad(Administrador, "Administrador", TenantPropietario, administradorEnBase: true);
        var alertas = new AlertasPlazoDerechos(admin, new CurrentUserServiceFalso(Administrador, "Administrador", TenantPropietario),
            mundo.Solicitudes, mundo.Reloj);
        var plazo = mundo.Solicitud.PlazoOrdinario;
        async Task<AvisosPlazoDerechos> En(DateOnly fecha)
        {
            mundo.Reloj.Ahora = new DateTimeOffset(DiaDeNegocio.InicioEnUtc(fecha));
            return await alertas.LeerAsync(default);
        }

        (await En(plazo.AddDays(-8))).HayAvisos.Should().BeFalse();
        (await En(plazo.AddDays(-7))).Should().Be(new AvisosPlazoDerechos(0, 0, 1));
        (await En(plazo)).Should().Be(new AvisosPlazoDerechos(0, 1, 0));
        var nuevo = mundo.Solicitud.PlazoMaximoProrrogable;
        mundo.Solicitud.Prorrogar(nuevo, "Complejidad", Administrador, mundo.Reloj.Ahora.UtcDateTime);
        (await En(plazo)).HayAvisos.Should().BeFalse();
        (await En(nuevo.AddDays(-7))).Should().Be(new AvisosPlazoDerechos(0, 0, 1));
        (await En(nuevo)).Should().Be(new AvisosPlazoDerechos(0, 1, 0));
        (await En(nuevo.AddDays(1))).Should().Be(new AvisosPlazoDerechos(1, 0, 0));
        mundo.Solicitud.Denegar("Motivo", Administrador, mundo.Reloj.Ahora.UtcDateTime);
        (await alertas.LeerAsync(default)).HayAvisos.Should().BeFalse();
    }

    [Theory]
    [InlineData(PapelActivo.Inbound)]
    [InlineData(PapelActivo.OperacionQueYaNoAutoriza)]
    public async Task Un_papel_no_admitido_oculta_los_plazos_incluso_al_Administrador_del_Tenant_propietario(PapelActivo papel)
    {
        var mundo = new Mundo();
        mundo.Reloj.Ahora = new DateTimeOffset(DiaDeNegocio.InicioEnUtc(mundo.Solicitud.PlazoOrdinario));
        var admin = mundo.Autoridad(Administrador, "Administrador", TenantPropietario, administradorEnBase: true);
        var cuenta = new Inbound.UsuarioLecturaInboundFalso(papel, "Administrador", Administrador);
        var alertas = new AlertasPlazoDerechos(admin, cuenta, mundo.Solicitudes, mundo.Reloj);

        (await alertas.LeerAsync(default)).HayAvisos.Should().BeFalse();
        mundo.Solicitudes.LecturasPlazos.Should().Be(0);
    }

    [Fact]
    public async Task La_campana_revalida_la_capacidad_antes_de_leer_incluso_el_recuento()
    {
        var mundo = new Mundo();
        mundo.Reloj.Ahora = new DateTimeOffset(DiaDeNegocio.InicioEnUtc(mundo.Solicitud.PlazoOrdinario));
        var admin = mundo.Autoridad(Administrador, "Administrador", TenantPropietario, administradorEnBase: true);
        var cuenta = new CurrentUserServiceFalso(Coordinadora, "CoordinadorCae", TenantPropietario);
        var alertas = new AlertasPlazoDerechos(mundo.Autoridad(Coordinadora, "CoordinadorCae", TenantPropietario),
            cuenta, mundo.Solicitudes, mundo.Reloj);
        (await alertas.LeerAsync(default)).HayAvisos.Should().BeFalse();
        (await mundo.Conceder(admin, Coordinadora, TenantPropietario)).EsExitoso.Should().BeTrue();
        var cruzada = new AlertasPlazoDerechos(mundo.Autoridad(Coordinadora, "CoordinadorCae", TenantOperadorExterno),
            cuenta, mundo.Solicitudes, mundo.Reloj);
        (await cruzada.LeerAsync(default)).HayAvisos.Should().BeFalse();
        mundo.Solicitudes.LecturasPlazos.Should().Be(0);
        (await alertas.LeerAsync(default)).VencenHoy.Should().Be(1);
        mundo.Concesiones.Filas.Single().Revocar(Administrador, mundo.Reloj.Ahora.UtcDateTime);
        (await alertas.LeerAsync(default)).HayAvisos.Should().BeFalse();
        mundo.Solicitudes.LecturasPlazos.Should().Be(1);
    }

    private static ActorAuditoria Normal(Guid usuario) => new(usuario, null, TipoViaAcceso.Normal, null);

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public DateTimeOffset Ahora { get; set; } = ahora;

        public override DateTimeOffset GetUtcNow() => Ahora;
    }

    private sealed class Mundo
    {
        public ConcesionesFalsas Concesiones { get; } = new();
        public SolicitudesFalsas Solicitudes { get; } = new();
        public TrabajadorRepositorioFalso Trabajadores { get; } = new();
        public UnitOfWorkFalso UnitOfWork { get; } = new();

        // Reloj fijo: la solicitud se recibe el 16-nov-2026 y su plazo ordinario es el 16-dic-2026.
        public RelojFijo Reloj { get; } = new(new DateTimeOffset(2026, 11, 16, 10, 0, 0, TimeSpan.Zero));
        public SolicitudDerechoInteresado Solicitud { get; }

        public Mundo()
        {
            Solicitud = SolicitudDerechoInteresado.Registrar(
                TipoDerechoInteresado.Supresion, CanalEntradaSolicitudDerecho.CorreoElectronico, DiaDeNegocio.Hoy(Reloj),
                "Paula Campos", null, null, GestoraExterna, DiaDeNegocio.Hoy(Reloj), Reloj.GetUtcNow().UtcDateTime);
            Solicitudes.Existentes.Add(Solicitud);
        }

        public AutoridadCapacidadesTenant Autoridad(
            Guid usuario, string? rolEfectivo, Guid? tenantOrigen, bool administradorEnBase = false,
            SesionPrivilegiadaActiva? sesion = null, ActorAuditoria? actor = null, bool cuentaActiva = true,
            bool conTenantActual = true, Guid? tenantDeCuenta = null)
        {
            var tenant = TenantPropietario;
            return new AutoridadCapacidadesTenant(
                new TenantActualFijo(conTenantActual ? tenant : null),
                new CurrentUserServiceFalso(usuario, rolEfectivo, tenantOrigen),
                new SesionPrivilegiadaFalsa(sesion),
                new ActorFijo(actor ?? Normal(usuario)),
                new AdministradorFalso(administradorEnBase ? tenant : null),
                new DirectorioUsuariosServiceFalso(tenantDelUsuario: tenantDeCuenta, cuentaActivaConRol: cuentaActiva),
                Concesiones);
        }

        public async Task<Result> Conceder(
            IAutoridadCapacidadesTenant autoridad, Guid beneficiario, Guid tenantDelBeneficiario, bool cuentaConEscritura = true)
        {
            var actor = await autoridad.EsAdministradorDelTenantPropietarioAsync(default) ? Administrador : Coordinadora;
            return await new ConcederCapacidadTenantCommandHandler(
                    autoridad, new TenantActualFijo(TenantPropietario), new ActorFijo(Normal(actor)),
                    new DirectorioUsuariosServiceFalso(tenantDelUsuario: tenantDelBeneficiario, cuentaActivaConRol: cuentaConEscritura),
                    Concesiones, Reloj)
                .Handle(new ConcederCapacidadTenantCommand(beneficiario, CapacidadTenant.DerechosDelInteresado), default);
        }

        public Task<Result<Guid>> Registrar(Guid registrador, Guid? trabajadorId, IAlcanceDatosService? alcance = null) =>
            new RegistrarSolicitudDerechoInteresadoCommandHandler(
                    new ActorFijo(Normal(registrador)), Trabajadores, alcance ?? new AlcanceDatosServiceFalso(),
                    Solicitudes, UnitOfWork, Reloj)
                .Handle(new RegistrarSolicitudDerechoInteresadoCommand(
                    TipoDerechoInteresado.Acceso, CanalEntradaSolicitudDerecho.Presencial, DiaDeNegocio.Hoy(Reloj),
                    "Paula Campos", trabajadorId, null), default);

        private TramitarSolicitudDerechoInteresadoCommandHandler Tramitar(IAutoridadCapacidadesTenant autoridad, Guid actor) =>
            new(autoridad, new ActorFijo(Normal(actor)), Solicitudes, UnitOfWork, Reloj);

        public Task<Result> Verificar(IAutoridadCapacidadesTenant autoridad, Guid actor) =>
            Tramitar(autoridad, actor).Handle(new VerificarIdentidadSolicitudDerechoCommand(Solicitud.Id, Solicitud.Version), default);

        public Task<Result> Iniciar(IAutoridadCapacidadesTenant autoridad, Guid actor) =>
            Tramitar(autoridad, actor).Handle(new IniciarTramitacionSolicitudDerechoCommand(Solicitud.Id, Solicitud.Version), default);

        public Task<Result> Denegar(IAutoridadCapacidadesTenant autoridad, Guid actor) =>
            Tramitar(autoridad, actor).Handle(new DenegarSolicitudDerechoCommand(Solicitud.Id, "Motivo.", Solicitud.Version), default);

        public async Task<IReadOnlyList<Result>> RecorrerHastaResolver(IAutoridadCapacidadesTenant autoridad, Guid actor)
        {
            var t = Tramitar(autoridad, actor);
            return
            [
                await t.Handle(new VerificarIdentidadSolicitudDerechoCommand(Solicitud.Id, Solicitud.Version), default),
                await t.Handle(new ProrrogarSolicitudDerechoCommand(
                    Solicitud.Id, Solicitud.PlazoOrdinario.AddDays(10), "Complejidad.", Solicitud.Version), default),
                await t.Handle(new IniciarTramitacionSolicitudDerechoCommand(Solicitud.Id, Solicitud.Version), default),
                await t.Handle(new ResolverSolicitudDerechoCommand(Solicitud.Id, "Hecho.", Solicitud.Version), default),
            ];
        }
    }

    private sealed class ConcesionesFalsas : IConcesionCapacidadTenantRepository
    {
        public List<ConcesionCapacidadTenant> Filas { get; } = [];

        public Task<ConcesionCapacidadTenant?> ObtenerVigenteAsync(
            Guid usuarioId, CapacidadTenant capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(Filas.FirstOrDefault(c => c.UsuarioId == usuarioId && c.Capacidad == capacidad && c.EstaVigente));

        public Task<bool> TieneVigenteAsync(Guid usuarioId, CapacidadTenant capacidad, CancellationToken cancellationToken) =>
            Task.FromResult(Filas.Any(c => c.UsuarioId == usuarioId && c.Capacidad == capacidad && c.EstaVigente));

        public void Agregar(ConcesionCapacidadTenant concesion) => Filas.Add(concesion);

        public Task<bool> GuardarConcesionAsync(CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class SolicitudesFalsas : ISolicitudDerechoInteresadoRepository
    {
        public List<SolicitudDerechoInteresado> Existentes { get; } = [];
        public List<SolicitudDerechoInteresado> Agregadas { get; } = [];

        public Task<SolicitudDerechoInteresado?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(Existentes.FirstOrDefault(s => s.Id == id));

        public Task<PaginaSolicitudesDerecho> ListarAsync(int pagina, CancellationToken cancellationToken) =>
            Task.FromResult(new PaginaSolicitudesDerecho(Existentes
                .Select(s => new FilaSolicitudDerecho(s.Id, s.Tipo, s.NombreInteresado, s.Estado, s.PlazoVencimiento))
                .ToList(), pagina, Existentes.Count));

        public int LecturasPlazos { get; private set; }

        public Task<IReadOnlyList<DateOnly>> PlazosAbiertosHastaAsync(DateOnly hasta, CancellationToken cancellationToken)
        {
            LecturasPlazos++;
            return Task.FromResult<IReadOnlyList<DateOnly>>(Existentes
                .Where(s => !s.EstaCerrada && s.PlazoVencimiento <= hasta).Select(s => s.PlazoVencimiento).ToList());
        }

        public void Agregar(SolicitudDerechoInteresado solicitud) => Agregadas.Add(solicitud);
    }

    private sealed class ActorFijo(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);

        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }

    private sealed class AdministradorFalso(Guid? tenantDelAdministrador) : IAdministradorDelTenantPropietario
    {
        public Task<bool> EsAdministradorEnBaseAsync(Guid usuarioId, Guid tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(tenantDelAdministrador == tenantId);
    }

    private sealed class TenantActualFijo(Guid? tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }

    private sealed class SesionPrivilegiadaFalsa(SesionPrivilegiadaActiva? sesion) : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(sesion);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(sesion);
    }
}
