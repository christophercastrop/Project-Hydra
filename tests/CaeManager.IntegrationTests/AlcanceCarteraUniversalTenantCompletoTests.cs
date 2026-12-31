using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.CentrosInbound;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Vehiculos;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests;

/// <summary>
/// Decisión del propietario 2026-09-23: la Asignación de Cartera de un Gestor CAE es sobre el Tenant
/// entero, y con ella vigente el Gestor CAE ve y gestiona todas las ramas operativas de ese Tenant
/// —Clientes empresariales, Centros, Empresas, Subcontratas, Trabajadores y Vehículos— estén o no
/// unidas entre sí por un Centro, una Relación Empresarial o una Asignación.
///
/// Es autoridad de Operación, no de Propiedad: el alcance total del Tenant sigue sin concederse
/// (<see cref="AlcanceDatosService.TieneAccesoTotalAsync"/> = false) y las listas son explícitas, no
/// <c>null</c>. En Outbound el Gestor CAE sin cartera vigente no alcanza datos. Con papel Inbound
/// decide la Asignación de Operación sobre el Tenant TCE entero (Q25), sin Asignación de Cartera.
///
/// Mide <see cref="AlcanceDatosService"/> contra PostgreSQL real, con el filtro global de Tenant del
/// <see cref="CaeManagerDbContext"/>; la RLS no cambia en este incremento y no se prueba aquí.
/// </summary>
public class AlcanceCarteraUniversalTenantCompletoTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _otroTenant = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto(_tenant);
        await contexto.Database.MigrateAsync();
    }

    public async Task DisposeAsync() => await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    /// <summary>
    /// Un Tenant con piezas sueltas: nada de lo que sigue está unido a un Cliente empresarial por un
    /// Centro, una Relación Empresarial ni una Asignación, salvo lo que el nombre indique.
    /// </summary>
    private sealed record Escenario(
        Guid Cliente, Guid Propia, Guid OtraPropia, Guid Subcontrata,
        Guid CentroDelCliente, Guid CentroSinClienteEmpresarial,
        Guid TrabajadorPropio, Guid TrabajadorDeSubcontrata,
        Guid VehiculoPropio, Guid VehiculoDeSubcontrata);

    private async Task<Escenario> SembrarAsync(Guid tenant, string sufijo)
    {
        await using var contexto = CrearContexto(tenant);
        var cliente = Empresa.CrearComoCliente($"Cliente {sufijo}", "B10380186", false, null, null);
        var propia = new Empresa($"Empresa propia {sufijo}", "B10380194");
        var otraPropia = new Empresa($"Otra Empresa propia {sufijo}", "B10380202");
        var subcontrata = Empresa.CrearComoSubcontrata($"Subcontrata {sufijo}", null, "Estandar");
        contexto.Empresas.AddRange(cliente, propia, otraPropia, subcontrata);
        await contexto.SaveChangesAsync();

        var centroDelCliente = new Centro(cliente.Id, propia.Id, $"Centro del Cliente {sufijo}");
        // Centro cuyo «cliente» es una Empresa sin marca de Cliente empresarial (EsCritico null).
        var centroSinCliente = new Centro(otraPropia.Id, otraPropia.Id, $"Centro sin Cliente {sufijo}");
        contexto.Centros.AddRange(centroDelCliente, centroSinCliente);
        var trabajadorPropio = Trabajador.DeEmpresa(propia.Id, "Nora", "Vidal", "12345678Z");
        var trabajadorSub = Trabajador.DeSubcontrata(subcontrata.Id, "Leo", "Mas", "11111111H");
        contexto.Trabajadores.AddRange(trabajadorPropio, trabajadorSub);
        var vehiculoPropio = Vehiculo.DeEmpresa(propia.Id, "Furgoneta", "Modelo", $"1234ABC{sufijo}");
        var vehiculoSub = Vehiculo.DeSubcontrata(subcontrata.Id, "Camión", "Modelo", $"5678DEF{sufijo}");
        contexto.Vehiculos.AddRange(vehiculoPropio, vehiculoSub);
        await contexto.SaveChangesAsync();

        return new Escenario(cliente.Id, propia.Id, otraPropia.Id, subcontrata.Id,
            centroDelCliente.Id, centroSinCliente.Id, trabajadorPropio.Id, trabajadorSub.Id,
            vehiculoPropio.Id, vehiculoSub.Id);
    }

    private async Task OtorgarCarteraAsync(Guid tenant, Guid usuarioId, AmbitoAsignacion ambito,
        DateTime? vigenciaHasta = null)
    {
        await using var contexto = CrearContexto(tenant);
        var ahora = DateTime.UtcNow;
        var raiz = AsignacionOperacion.Raiz(tenant, ServicioCae.Outbound, ahora.AddDays(-2), ahora);
        contexto.AsignacionesOperacion.Add(raiz);
        contexto.AsignacionesCartera.Add(AsignacionCartera.Interna(raiz, usuarioId, ambito, ahora.AddDays(-1), vigenciaHasta, ahora));
        await contexto.SaveChangesAsync();
    }

    private async Task AltaUsuarioAsync(Guid tenant, Guid usuarioId, Guid? clienteId = null, Guid? coordinadorUsuarioId = null,
        bool desactivado = false)
    {
        await using var contexto = CrearContexto(tenant);
        var usuario = new ApplicationUser
        {
            Id = usuarioId,
            UserName = $"u-{usuarioId:N}@ejemplo.test",
            Email = $"u-{usuarioId:N}@ejemplo.test",
            ClienteId = clienteId,
            CoordinadorUsuarioId = coordinadorUsuarioId,
            TenantId = tenant
        };
        if (desactivado) usuario.Desactivar();
        contexto.Users.Add(usuario);
        await contexto.SaveChangesAsync();
    }

    private sealed record Alcance(
        bool AccesoTotal, bool TenantEntero,
        IReadOnlyList<Guid>? Clientes, IReadOnlyList<Guid>? Centros, IReadOnlyList<Guid>? CentrosGestion,
        IReadOnlyList<Guid>? Empresas, IReadOnlyList<Guid>? EmpresasGestion,
        IReadOnlyList<Guid>? Subcontratas, IReadOnlyList<Guid>? SubcontratasGestion,
        IReadOnlyList<Guid>? Trabajadores, IReadOnlyList<Guid>? Vehiculos,
        // D-6 b, R-3a: la cola de triaje de Comunicaciones (IAlcanceDatosService.TriajeVisibleAsync).
        bool Triaje);

    /// <param name="tenantOrigen">Tenant de origen de la sesión; por defecto el que se opera.</param>
    /// <param name="porOperacion">El rol se resolvió por la Asignación de Operación de un Tenant beneficiario (lo pasa al doble).</param>
    private async Task<Alcance> MedirAsync(Guid usuarioId, string? rol, Guid tenant, Guid? gestorDeLente = null,
        Guid? tenantOrigen = null, bool porOperacion = false)
    {
        await using var contexto = CrearContexto(tenant);
        var s = new AlcanceDatosService(contexto,
            new CurrentUserServiceFalso(usuarioId, rol, tenantOrigenId: tenantOrigen ?? tenant, porOperacion: porOperacion),
            new TenantActualAmbiental { TenantId = tenant }, new SesionPrivilegiadaAusente(),
            gestorDeLente is { } g ? new LenteGestorFija(g) : null);
        return new Alcance(
            await s.TieneAccesoTotalAsync(), await s.AlcanzaElTenantEnteroAsync(),
            await s.ObtenerClienteIdsVisiblesAsync(), await s.ObtenerCentroIdsVisiblesAsync(), await s.ObtenerCentroIdsParaGestionAsync(),
            await s.ObtenerEmpresaIdsVisiblesAsync(), await s.ObtenerEmpresaIdsParaGestionAsync(),
            await s.ObtenerSubcontrataIdsVisiblesAsync(), await s.ObtenerSubcontrataIdsParaGestionAsync(),
            await s.ObtenerTrabajadorIdsVisiblesAsync(), await s.ObtenerVehiculoIdsVisiblesAsync(),
            await s.TriajeVisibleAsync());
    }

    private static void DebeAlcanzarTodoElTenant(Alcance a, Escenario e)
    {
        // AssertionScope: una rama que falle no oculta a las demás (la medición es rama por rama).
        using var _ = new AssertionScope();
        a.AccesoTotal.Should().BeFalse("la cartera es autoridad de Operación, no el alcance total de un rol de Propiedad");
        a.TenantEntero.Should().BeTrue("la cartera universal alcanza el Tenant entero (Cuadro de dirección)");
        a.Clientes.Should().NotBeNull().And.Contain(e.Cliente)
            .And.NotContain([e.Propia, e.OtraPropia, e.Subcontrata], "Outbound conserva solo los Clientes empresariales");
        a.Centros.Should().NotBeNull().And.Contain([e.CentroDelCliente, e.CentroSinClienteEmpresarial]);
        a.CentrosGestion.Should().NotBeNull().And.Contain([e.CentroDelCliente, e.CentroSinClienteEmpresarial]);
        a.Empresas.Should().NotBeNull().And.Contain([e.Propia, e.OtraPropia]);
        a.EmpresasGestion.Should().NotBeNull().And.Contain([e.Propia, e.OtraPropia]);
        a.Subcontratas.Should().NotBeNull().And.Contain(e.Subcontrata, "una Subcontrata sin Relación Empresarial también es del Tenant");
        // Los Commands de Subcontrata cargan la Empresa sin comprobar su tipo: si esta lista trajera
        // la Empresa propia o un Cliente empresarial, se podrían tratar como Subcontrata.
        a.SubcontratasGestion.Should().NotBeNull().And.Contain(e.Subcontrata)
            .And.NotContain([e.Propia, e.OtraPropia, e.Cliente], "solo las Empresas que son Subcontrata");
        a.Trabajadores.Should().NotBeNull().And.Contain([e.TrabajadorPropio, e.TrabajadorDeSubcontrata],
            "un Trabajador de Subcontrata sin Asignación también es del Tenant");
        a.Vehiculos.Should().NotBeNull().And.Contain([e.VehiculoPropio, e.VehiculoDeSubcontrata]);
        a.Triaje.Should().BeTrue("un rol de gestión de Comunicaciones con el Tenant entero ve la cola de triaje");
    }

    private static void NoDebeAlcanzarNada(Alcance a)
    {
        a.AccesoTotal.Should().BeFalse();
        a.TenantEntero.Should().BeFalse("sin cartera no se alcanza el Tenant entero");
        foreach (var lista in new[] { a.Clientes, a.Centros, a.CentrosGestion, a.Empresas, a.EmpresasGestion,
                     a.Subcontratas, a.SubcontratasGestion, a.Trabajadores, a.Vehiculos })
            lista.Should().NotBeNull("sin cartera el alcance es [] (falla cerrado), no null").And.BeEmpty();
        a.Triaje.Should().BeFalse("sin ámbito no se ve la cola de triaje");
    }

    [Theory]
    [InlineData(Roles.GestorCae)]
    [InlineData(Roles.CoordinadorCae)]
    public async Task Inbound_por_operacion_incluye_a_la_Empresa_propia_titular_sin_convertirla_en_Cliente_empresarial(string rol)
    {
        var e = await SembrarAsync(_tenant, "A");
        await SembrarAsync(_otroTenant, "B");
        await using var db = CrearContexto(_tenant);
        // Propia solo figura como ejecutora. OtraPropia es la titular del Centro propio.
        // Una contraparte sin el discriminador histórico tampoco entra por ser titular.
        var ajeno = new Centro(e.Subcontrata, e.Propia, "Centro de una contraparte");
        db.Centros.Add(ajeno);
        await db.SaveChangesAsync();
        var usuario = Guid.NewGuid();
        var actual = new TenantActualAmbiental { TenantId = _tenant };
        var sesion = new CurrentUserServiceFalso(usuario, rol, _otroTenant, porOperacion: true, papel: PapelActivo.Inbound);
        var alcance = new AlcanceDatosService(db, sesion, actual, new SesionPrivilegiadaAusente());

        using (AmbitoPeticionInbound.Abrir())
        {
            (await alcance.TieneAccesoTotalAsync()).Should().BeFalse();
            (await alcance.ObtenerCentroIdsVisiblesAsync()).Should().Contain(e.CentroSinClienteEmpresarial);
            (await alcance.ObtenerClienteIdsVisiblesAsync()).Should().BeEquivalentTo(new[] { e.Cliente, e.OtraPropia });
            (await ContratoAccesoAutorizacion.GestionableAsync(e.OtraPropia, alcance, default)).Should().BeTrue();
            var equipo = new EquipoBloqueado(usuario, new HashSet<Guid>());
            (await ContratoAccesoAutorizacion.VisibleAsync(e.OtraPropia, alcance, default, equipo)).Should().BeTrue();

            var permisos = new AutorizacionInbound(sesion);
            var selector = new ObtenerCentrosParaAltaContratoAccesoQueryHandler(db, db, alcance, permisos, actual);
            var opciones = await selector.Handle(new ObtenerCentrosParaAltaContratoAccesoQuery(), default);
            opciones.Select(c => c.Id).Should().BeEquivalentTo(new[] { e.CentroDelCliente, e.CentroSinClienteEmpresarial });
            var ficha = new ObtenerCentroInboundPorIdQueryHandler(db, db, alcance, permisos, actual);
            var detalle = await ficha.Handle(new(e.CentroSinClienteEmpresarial), default);
            (detalle?.Id).Should().Be(e.CentroSinClienteEmpresarial);
            (await ficha.Handle(new(ajeno.Id), default)).Should().BeNull();
        }

        // La misma instancia conserva la caché, pero fuera de una petición Inbound el papel no abre datos.
        (await alcance.ObtenerClienteIdsVisiblesAsync()).Should().BeEmpty();
        (await ContratoAccesoAutorizacion.GestionableAsync(e.OtraPropia, alcance, default)).Should().BeFalse();
    }

    [Fact]
    public async Task Inbound_sin_Clientes_empresariales_excluye_a_la_Empresa_propia_dada_de_baja_aunque_tenga_contrato()
    {
        await using var db = CrearContexto(_tenant);
        var propia = new Empresa("Empresa propia", "B10380194");
        var contraparte = Empresa.CrearComoContraparte("Empresa contratista", "B10380202");
        db.Empresas.AddRange(propia, contraparte);
        var centro = new Centro(propia.Id, propia.Id, "Centro propio");
        db.Centros.Add(centro);
        await db.SaveChangesAsync();
        var contrato = ContratoAcceso.Crear(propia.Id, centro.Id, contraparte.Id, new DateOnly(2026, 1, 1), null, null);
        db.ContratosAcceso.Add(contrato);
        await db.SaveChangesAsync();

        using var peticion = AmbitoPeticionInbound.Abrir();
        var alcance = new AlcanceDatosService(db,
            new CurrentUserServiceFalso(Guid.NewGuid(), Roles.GestorCae, _otroTenant, porOperacion: true, papel: PapelActivo.Inbound),
            new TenantActualAmbiental { TenantId = _tenant }, new SesionPrivilegiadaAusente());
        var visibles = await ContratoAccesoAutorizacion.VisiblesAsync(db.ContratosAcceso, alcance, default);
        (await visibles.Select(c => c.Id).ToListAsync()).Should().Equal(contrato.Id);

        propia.MarcarComoEliminado(Guid.NewGuid());
        await db.SaveChangesAsync();
        alcance.Invalidar();
        (await alcance.ObtenerClienteIdsVisiblesAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(PapelActivo.Inbound, false)]
    [InlineData(PapelActivo.OperacionQueYaNoAutoriza, true)]
    public async Task Sin_operacion_Inbound_que_autorice_no_se_gestiona_el_Centro_propio(PapelActivo papel, bool porOperacion)
    {
        var e = await SembrarAsync(_tenant, "A");
        await using var db = CrearContexto(_tenant);
        var alcance = new AlcanceDatosService(db,
            new CurrentUserServiceFalso(Guid.NewGuid(), Roles.GestorCae, _otroTenant, porOperacion: porOperacion, papel: papel),
            new TenantActualAmbiental { TenantId = _tenant }, new SesionPrivilegiadaAusente());
        using var peticion = AmbitoPeticionInbound.Abrir();
        (await alcance.ObtenerClienteIdsVisiblesAsync()).Should().BeEmpty();
        (await ContratoAccesoAutorizacion.GestionableAsync(e.OtraPropia, alcance, default)).Should().BeFalse();
    }

    [Fact]
    public async Task Una_peticion_Inbound_no_amplia_el_ambito_universal_de_Outbound()
    {
        var e = await SembrarAsync(_tenant, "A");
        var gestor = Guid.NewGuid();
        await OtorgarCarteraAsync(_tenant, gestor, AmbitoAsignacion.Universal);
        await using var db = CrearContexto(_tenant);
        var alcance = new AlcanceDatosService(db,
            new CurrentUserServiceFalso(gestor, Roles.GestorCae, _tenant, papel: PapelActivo.Outbound),
            new TenantActualAmbiental { TenantId = _tenant }, new SesionPrivilegiadaAusente());
        using var peticion = AmbitoPeticionInbound.Abrir();
        (await alcance.ObtenerClienteIdsVisiblesAsync()).Should().Equal(e.Cliente);
        (await ContratoAccesoAutorizacion.GestionableAsync(e.OtraPropia, alcance, default)).Should().BeFalse();
    }

    [Theory]
    [InlineData(Roles.GestorCae, PapelActivo.Inbound, true)]
    [InlineData(Roles.CoordinadorCae, PapelActivo.Inbound, true)]
    [InlineData(Roles.CoordinadorCae, PapelActivo.Outbound, false)]
    public async Task Al_operar_el_Tenant_entero_solo_el_papel_Inbound_incluye_a_la_Empresa_propia_titular_del_Centro(
        string rol, PapelActivo papel, bool incluyeTitularPropia)
    {
        var e = await SembrarAsync(_tenant, "A");
        await SembrarAsync(_otroTenant, "B");
        var usuario = new CurrentUserServiceFalso(Guid.NewGuid(), rol, _otroTenant, porOperacion: true, papel: papel);
        await using var contexto = CrearContexto(_tenant);
        var alcance = new AlcanceDatosService(contexto, usuario,
            new TenantActualAmbiental { TenantId = _tenant }, new SesionPrivilegiadaAusente());

        using (AmbitoPeticionInbound.Abrir())
        {
            (await alcance.TieneAccesoTotalAsync()).Should().BeFalse();
            (await alcance.AlcanzaElTenantEnteroAsync()).Should().BeTrue();
            // Propia participa en el Centro del Cliente empresarial. Solo OtraPropia es titular de un Centro.
            Guid[] esperados = incluyeTitularPropia ? [e.Cliente, e.OtraPropia] : [e.Cliente];
            (await alcance.ObtenerClienteIdsVisiblesAsync()).Should().BeEquivalentTo(esperados);
            (await ContratoAccesoAutorizacion.GestionableAsync(e.OtraPropia, alcance, CancellationToken.None))
                .Should().Be(incluyeTitularPropia);
        }

        if (papel == PapelActivo.Inbound)
            (await alcance.ObtenerClienteIdsVisiblesAsync()).Should().BeEmpty("la petición de Inbound ya terminó");
    }

    [Fact]
    public async Task Gestor_con_cartera_universal_vigente_alcanza_todas_las_ramas_del_Tenant()
    {
        var e = await SembrarAsync(_tenant, "A");
        var gestor = Guid.NewGuid();
        await OtorgarCarteraAsync(_tenant, gestor, AmbitoAsignacion.Universal);

        DebeAlcanzarTodoElTenant(await MedirAsync(gestor, "GestorCae", _tenant), e);
    }

    [Fact]
    public async Task Gestor_con_cartera_universal_alcanza_el_Tenant_aunque_no_tenga_ningun_Cliente_empresarial()
    {
        // Un Tenant Outbound recién incorporado puede tener solo su Empresa propia y Subcontratas.
        // Que la lista de Clientes salga vacía no puede cortar las demás ramas.
        Guid propia, subcontrata, centro, trabajadorPropio, trabajadorSub, vehiculoSub;
        await using (var contexto = CrearContexto(_tenant))
        {
            var p = new Empresa("Empresa propia sin Clientes", "B10380194");
            var s = Empresa.CrearComoSubcontrata("Subcontrata sin Clientes", null, "Estandar");
            contexto.Empresas.AddRange(p, s);
            await contexto.SaveChangesAsync();
            var c = new Centro(p.Id, p.Id, "Centro propio");
            var tp = Trabajador.DeEmpresa(p.Id, "Nora", "Vidal", "12345678Z");
            var ts = Trabajador.DeSubcontrata(s.Id, "Leo", "Mas", "11111111H");
            var vs = Vehiculo.DeSubcontrata(s.Id, "Camión", "Modelo", "5678DEF");
            contexto.Centros.Add(c);
            contexto.Trabajadores.AddRange(tp, ts);
            contexto.Vehiculos.Add(vs);
            await contexto.SaveChangesAsync();
            (propia, subcontrata, centro, trabajadorPropio, trabajadorSub, vehiculoSub) = (p.Id, s.Id, c.Id, tp.Id, ts.Id, vs.Id);
        }
        var gestor = Guid.NewGuid();
        await OtorgarCarteraAsync(_tenant, gestor, AmbitoAsignacion.Universal);

        var a = await MedirAsync(gestor, "GestorCae", _tenant);

        using var _ = new AssertionScope();
        a.Clientes.Should().NotBeNull().And.BeEmpty("el Tenant no tiene ningún Cliente");
        a.Centros.Should().NotBeNull().And.Contain(centro);
        a.CentrosGestion.Should().NotBeNull().And.Contain(centro);
        a.Empresas.Should().NotBeNull().And.Contain(propia);
        a.EmpresasGestion.Should().NotBeNull().And.Contain(propia);
        a.Subcontratas.Should().NotBeNull().And.Contain(subcontrata);
        a.SubcontratasGestion.Should().NotBeNull().And.Contain(subcontrata);
        a.Trabajadores.Should().NotBeNull().And.Contain([trabajadorPropio, trabajadorSub]);
        a.Vehiculos.Should().NotBeNull().And.Contain(vehiculoSub);
    }

    [Fact]
    public async Task Coordinador_con_un_Gestor_con_cartera_universal_alcanza_todas_las_ramas_del_Tenant()
    {
        var e = await SembrarAsync(_tenant, "A");
        var coordinador = Guid.NewGuid();
        var gestor = Guid.NewGuid();
        await AltaUsuarioAsync(_tenant, coordinador);
        await AltaUsuarioAsync(_tenant, gestor, coordinadorUsuarioId: coordinador);
        await OtorgarCarteraAsync(_tenant, gestor, AmbitoAsignacion.Universal);

        DebeAlcanzarTodoElTenant(await MedirAsync(coordinador, "CoordinadorCae", _tenant), e);
    }

    [Fact]
    public async Task Coordinador_sigue_heredando_la_cartera_universal_de_un_Gestor_desactivado()
    {
        // Desactivar a un Gestor CAE retira sus Asignaciones de Cartera externas de Tenants beneficiarios
        // (decisión del 2026-11-14), pero conserva la interna de la operación raíz (decisión del
        // 2026-11-16), que es la que siembra este test; su Coordinador CAE la sigue heredando, por
        // continuidad del servicio.
        var e = await SembrarAsync(_tenant, "A");
        var coordinador = Guid.NewGuid();
        var gestor = Guid.NewGuid();
        await AltaUsuarioAsync(_tenant, coordinador);
        await AltaUsuarioAsync(_tenant, gestor, coordinadorUsuarioId: coordinador, desactivado: true);
        await OtorgarCarteraAsync(_tenant, gestor, AmbitoAsignacion.Universal);

        DebeAlcanzarTodoElTenant(await MedirAsync(coordinador, "CoordinadorCae", _tenant), e);
    }

    [Fact]
    public async Task Coordinador_con_cartera_universal_propia_y_sin_equipo_alcanza_todas_las_ramas_del_Tenant()
    {
        // ADR-011 § 2.7, enmienda 2026-10-08: el relevo del principal emite al Coordinador CAE una
        // Asignación de Cartera suya. Sin nadie en su equipo, su alcance sale de ella.
        var e = await SembrarAsync(_tenant, "A");
        var coordinador = Guid.NewGuid();
        await AltaUsuarioAsync(_tenant, coordinador);
        await OtorgarCarteraAsync(_tenant, coordinador, AmbitoAsignacion.Universal);

        DebeAlcanzarTodoElTenant(await MedirAsync(coordinador, "CoordinadorCae", _tenant), e);
    }

    [Fact]
    public async Task Coordinador_sin_cartera_propia_ni_equipo_con_cartera_no_alcanza_nada()
    {
        await SembrarAsync(_tenant, "A");
        var coordinador = Guid.NewGuid();
        var gestorSinCartera = Guid.NewGuid();
        await AltaUsuarioAsync(_tenant, coordinador);
        await AltaUsuarioAsync(_tenant, gestorSinCartera, coordinadorUsuarioId: coordinador);
        // La cartera de alguien que no le reporta no le da nada.
        await OtorgarCarteraAsync(_tenant, Guid.NewGuid(), AmbitoAsignacion.Universal);

        NoDebeAlcanzarNada(await MedirAsync(coordinador, "CoordinadorCae", _tenant));
    }

    /// <summary>
    /// Decisión de Chris del 2026-10-20 (<c>AlcanceDatosService</c>, rama <c>OperaPorAsignacionDeOperacionAsync</c>): en
    /// un Tenant beneficiario que opera por la Asignación de Operación de su Operador CAE externo, el Coordinador CAE
    /// alcanza el Tenant entero sin Asignación de Cartera, y el Gestor CAE no. Es la condición que pide la confirmación del
    /// aviso del hueco de correo (<c>ReconocerAvisoHuecoCommand</c>, issue #2124): sin esta prueba, que el Coordinador CAE
    /// por Asignación de Operación confirme sin cartera propia solo lo decía el comentario. Ninguno de los dos tiene
    /// cartera: el Tenant de origen es otro y no se otorga ninguna.
    /// </summary>
    [Theory]
    [InlineData("CoordinadorCae", true)]
    [InlineData("GestorCae", false)]
    public async Task Por_Asignacion_de_Operacion_sin_cartera_el_Coordinador_alcanza_el_Tenant_entero_y_el_Gestor_no(
        string rol, bool alcanzaElTenantEntero)
    {
        await SembrarAsync(_tenant, "A");

        var a = await MedirAsync(Guid.NewGuid(), rol, _tenant, tenantOrigen: _otroTenant, porOperacion: true);

        a.TenantEntero.Should().Be(alcanzaElTenantEntero);
        a.AccesoTotal.Should().BeFalse("la vía de Operación da el Tenant entero por cartera universal, no el acceso total");
        a.Triaje.Should().Be(alcanzaElTenantEntero, "la cola de triaje sigue al Tenant entero, no al rol");
    }

    [Fact]
    public async Task Gestor_sin_cartera_o_con_la_cartera_universal_caducada_no_alcanza_nada()
    {
        await SembrarAsync(_tenant, "A");
        var caducado = Guid.NewGuid();
        await OtorgarCarteraAsync(_tenant, caducado, AmbitoAsignacion.Universal, vigenciaHasta: DateTime.UtcNow.AddMinutes(-1));

        NoDebeAlcanzarNada(await MedirAsync(Guid.NewGuid(), "GestorCae", _tenant));
        NoDebeAlcanzarNada(await MedirAsync(caducado, "GestorCae", _tenant));
    }

    [Fact]
    public async Task La_cartera_universal_en_un_Tenant_no_alcanza_nada_de_otro_Tenant()
    {
        var a = await SembrarAsync(_tenant, "A");
        var b = await SembrarAsync(_otroTenant, "B");
        var gestor = Guid.NewGuid();
        await OtorgarCarteraAsync(_tenant, gestor, AmbitoAsignacion.Universal);

        var enA = await MedirAsync(gestor, "GestorCae", _tenant);
        DebeAlcanzarTodoElTenant(enA, a);
        var todasEnA = new[] { enA.Clientes, enA.Centros, enA.Empresas, enA.Subcontratas, enA.Trabajadores, enA.Vehiculos }
            .SelectMany(l => l!).ToHashSet();
        todasEnA.Should().NotContain([b.Cliente, b.Propia, b.OtraPropia, b.Subcontrata, b.CentroDelCliente,
            b.CentroSinClienteEmpresarial, b.TrabajadorPropio, b.TrabajadorDeSubcontrata, b.VehiculoPropio, b.VehiculoDeSubcontrata]);

        // El mismo Gestor CAE, situado en el otro Tenant sin cartera allí: alcance cero.
        NoDebeAlcanzarNada(await MedirAsync(gestor, "GestorCae", _otroTenant));
    }

    [Fact]
    public async Task El_rol_Cliente_no_gana_el_Tenant_y_no_gestiona_aunque_exista_una_cartera_universal()
    {
        var e = await SembrarAsync(_tenant, "A");
        var usuarioPortal = Guid.NewGuid();
        await AltaUsuarioAsync(_tenant, usuarioPortal, clienteId: e.Cliente);
        // Una cartera universal a nombre del propio usuario de portal no le cambia nada: el rol decide.
        await OtorgarCarteraAsync(_tenant, usuarioPortal, AmbitoAsignacion.Universal);

        var a = await MedirAsync(usuarioPortal, "Cliente", _tenant);

        a.Clientes.Should().Equal([e.Cliente], "control positivo: el portal ve su Cliente");
        a.TenantEntero.Should().BeFalse("el rol Cliente nunca alcanza el Tenant entero");
        a.Centros.Should().Contain(e.CentroDelCliente).And.NotContain(e.CentroSinClienteEmpresarial);
        a.Trabajadores.Should().NotContain([e.TrabajadorPropio, e.TrabajadorDeSubcontrata]);
        a.Subcontratas.Should().NotContain(e.Subcontrata);
        a.CentrosGestion.Should().BeEmpty();
        a.EmpresasGestion.Should().BeEmpty();
        a.SubcontratasGestion.Should().BeEmpty();
        a.Triaje.Should().BeFalse("el rol Cliente no ve la cola de triaje");
    }

    [Fact]
    public async Task Consulta_sigue_con_alcance_total_de_lectura()
    {
        await SembrarAsync(_tenant, "A");

        var a = await MedirAsync(Guid.NewGuid(), "Consulta", _tenant);

        a.AccesoTotal.Should().BeTrue();
        a.TenantEntero.Should().BeTrue("el acceso total de lectura es el Tenant entero");
        a.Trabajadores.Should().BeNull();
        a.Triaje.Should().BeTrue();
    }

    [Fact]
    public async Task Administrador_alcanza_el_Tenant_entero()
    {
        await SembrarAsync(_tenant, "A");

        var a = await MedirAsync(Guid.NewGuid(), "Administrador", _tenant);

        a.AccesoTotal.Should().BeTrue();
        a.TenantEntero.Should().BeTrue();
        a.Triaje.Should().BeTrue();
    }

    [Fact]
    public async Task Sin_rol_no_alcanza_el_Tenant_entero_ni_con_una_cartera_universal_a_su_nombre()
    {
        await SembrarAsync(_tenant, "A");
        var usuario = Guid.NewGuid();
        await OtorgarCarteraAsync(_tenant, usuario, AmbitoAsignacion.Universal);

        var a = await MedirAsync(usuario, rol: null, _tenant);

        a.AccesoTotal.Should().BeFalse();
        a.TenantEntero.Should().BeFalse("sin rol de negocio en la sesión falla cerrado");
        a.Triaje.Should().BeFalse("D-6 b, A-14: sin rol efectivo no se ve la cola de triaje");
    }

    [Fact]
    public async Task La_lente_de_demo_que_estrecha_a_un_Gestor_sin_el_Tenant_entero_no_alcanza_el_Tenant_entero()
    {
        var e = await SembrarAsync(_tenant, "A");
        var acotado = Guid.NewGuid();
        await OtorgarCarteraBajoOperacionAcotadaAsync(_tenant, acotado, operacionSobre: e.Cliente);

        // Un Administrador (Tenant entero) mirando con la lente de un Gestor CAE de cartera acotada, o sin cartera.
        (await MedirAsync(Guid.NewGuid(), "Administrador", _tenant)).TenantEntero.Should().BeTrue("control positivo sin lente");
        var conLenteAcotada = await MedirAsync(Guid.NewGuid(), "Administrador", _tenant, gestorDeLente: acotado);
        conLenteAcotada.TenantEntero.Should().BeFalse();
        conLenteAcotada.Triaje.Should().BeFalse("la lente de demo solo estrecha: con la de un Gestor acotado, sin triaje");
        (await MedirAsync(Guid.NewGuid(), "Administrador", _tenant, gestorDeLente: Guid.NewGuid())).TenantEntero.Should().BeFalse();
    }

    [Fact]
    public async Task La_lente_de_demo_de_un_Gestor_con_cartera_universal_muestra_el_Tenant_entero_sin_acceso_total()
    {
        var e = await SembrarAsync(_tenant, "A");
        var gestor = Guid.NewGuid();
        await OtorgarCarteraAsync(_tenant, gestor, AmbitoAsignacion.Universal);

        DebeAlcanzarTodoElTenant(await MedirAsync(Guid.NewGuid(), "Administrador", _tenant, gestorDeLente: gestor), e);
    }

    [Fact]
    public async Task Una_cartera_universal_bajo_una_operacion_acotada_a_un_Cliente_empresarial_solo_da_ese_Cliente()
    {
        var e = await SembrarAsync(_tenant, "A");
        var gestor = Guid.NewGuid();
        await OtorgarCarteraBajoOperacionAcotadaAsync(_tenant, gestor, operacionSobre: e.Cliente);

        var a = await MedirAsync(gestor, "GestorCae", _tenant);

        using var _ = new AssertionScope();
        a.AccesoTotal.Should().BeFalse();
        a.TenantEntero.Should().BeFalse("una cartera acotada a un Cliente empresarial no es el Tenant entero");
        a.Clientes.Should().Equal([e.Cliente], "el ámbito efectivo es la intersección con el de la operación que la ampara");
        a.Centros.Should().Contain(e.CentroDelCliente).And.NotContain(e.CentroSinClienteEmpresarial,
            "una operación acotada nunca concede el Tenant entero");
        a.Subcontratas.Should().NotContain(e.Subcontrata);
        a.Trabajadores.Should().NotContain(e.TrabajadorDeSubcontrata);
        a.Vehiculos.Should().NotContain(e.VehiculoDeSubcontrata);
        a.Triaje.Should().BeFalse("D-6 b, A-16: bajo una Asignación de Operación acotada no se ve la cola de triaje");

        // Entrar en una petición de Inbound desde el Tenant de origen tampoco amplía la cartera.
        await using var contexto = CrearContexto(_tenant);
        var usuario = new CurrentUserServiceFalso(gestor, Roles.GestorCae, _tenant, papel: PapelActivo.TenantDeOrigen);
        var alcance = new AlcanceDatosService(contexto, usuario,
            new TenantActualAmbiental { TenantId = _tenant }, new SesionPrivilegiadaAusente());
        using var peticion = AmbitoPeticionInbound.Abrir();
        (await ContratoAccesoAutorizacion.GestionableAsync(e.Cliente, alcance, CancellationToken.None)).Should().BeTrue();
        (await ContratoAccesoAutorizacion.GestionableAsync(e.OtraPropia, alcance, CancellationToken.None)).Should().BeFalse();
    }

    /// <summary>
    /// Una operación interna acotada a un Cliente empresarial (AsignacionOperacion.Interna) con una
    /// cartera colgada de ella. Hoy ningún productor la crea, pero el dominio la admite.
    /// </summary>
    private async Task OtorgarCarteraBajoOperacionAcotadaAsync(Guid tenant, Guid usuarioId, Guid operacionSobre)
    {
        await using var contexto = CrearContexto(tenant);
        var ahora = DateTime.UtcNow;
        var acotada = AsignacionOperacion.Interna(tenant, ServicioCae.Outbound,
            AmbitoAsignacion.DeRelacionCliente(operacionSobre), ahora.AddDays(-2), vigenciaHasta: null, ahora);
        contexto.AsignacionesOperacion.Add(acotada);
        contexto.AsignacionesCartera.Add(AsignacionCartera.Interna(acotada, usuarioId, AmbitoAsignacion.Universal, ahora.AddDays(-1), null, ahora));
        await contexto.SaveChangesAsync();
    }

    private sealed class LenteGestorFija(Guid gestorUsuarioId) : CaeManager.Application.VistaDemo.IVistaDemoActual
    {
        public Task<bool> EstaDisponibleAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<CaeManager.Application.VistaDemo.VistaDemoEfectiva?> ObtenerEfectivaAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<CaeManager.Application.VistaDemo.VistaDemoEfectiva?>(
                new(CaeManager.Application.VistaDemo.VistaDemo.GestorCae, gestorUsuarioId));

        public Task<IReadOnlyList<CaeManager.Application.VistaDemo.GestorDeVistaDemo>> ObtenerGestoresElegiblesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CaeManager.Application.VistaDemo.GestorDeVistaDemo>>([]);

        public Task<IReadOnlyList<Guid>?> ObtenerTenantIdsAcotadosAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Guid>?>(null);
    }

    private CaeManagerDbContext CrearContexto(Guid tenantId)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = tenantId };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options;
        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }
}
