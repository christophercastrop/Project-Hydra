using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Proyectos.Commands.CerrarProyecto;
using CaeManager.Application.Proyectos.Commands.ReabrirProyecto;
using CaeManager.Application.Proyectos.Queries.ObtenerProyectoPorId;
using CaeManager.Application.Proyectos.Queries.ObtenerProyectos;
using CaeManager.Application.Proyectos.Queries.ObtenerTecnicosProyecto;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Proyectos;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Application.Documentos;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Proyectos;

/// <summary>
/// El listado y el panel del Proyecto solo nombran a Trabajadores dentro del ámbito efectivo del
/// usuario. El recuento del detalle usa el mismo filtro, también bajo una Asignación de Operación
/// acotada a un Cliente empresarial (D-7).
///
/// <para>
/// Contra PostgreSQL real, autenticando como <c>cae_app_runtime</c> —RLS siempre aplica— con el
/// <see cref="TenantRlsConnectionInterceptor"/> real, y con el <see cref="AlcanceDatosService"/> y los
/// handlers de producción.
/// </para>
/// </summary>
public class TecnicosDeProyectoDentroDelAlcanceBajoRuntimeTests : IAsyncLifetime
{
    private static readonly DateOnly Inicio = new(2026, 3, 12);

    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();

    private readonly Tenant _propietario = new("Tenant propietario de prueba");
    private readonly Tenant _operadorExterno = new("Operador CAE externo de prueba");
    private readonly Tenant _otroPropietario = new("Otro Tenant propietario de prueba");

    private readonly Guid _administrador = Guid.NewGuid();
    private readonly Guid _direccion = Guid.NewGuid();
    private readonly Guid _consulta = Guid.NewGuid();
    private readonly Guid _gestorExterno = Guid.NewGuid();
    private readonly Guid _gestorSinCartera = Guid.NewGuid();
    private readonly Guid _gestorBajoOperacionAcotada = Guid.NewGuid();

    private Guid _clienteA;
    private Guid _proyectoA;
    private Guid _tecnicoDeLaEmpresaPropia;
    private Guid _tecnicoDeSubcontrataSinAsignacion;
    private Guid _tecnicoDeSubcontrataAsignadoAOtroCliente;

    private Guid _clienteDelOtroTenant;
    private Guid _proyectoDelOtroTenant;

    public async Task InitializeAsync()
    {
        var ahora = DateTime.UtcNow;

        await using (var contexto = ContextoDeSiembra(_propietario.Id))
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.AddRange(_propietario, _operadorExterno, _otroPropietario);

            // Los roles los siembran las migraciones.
            var roles = await contexto.Roles.AsNoTracking().ToDictionaryAsync(r => r.Name!, r => r.Id);

            void Cuenta(Guid id, Guid tenantId, string rol)
            {
                contexto.Users.Add(new ApplicationUser
                {
                    Id = id,
                    TenantId = tenantId,
                    UserName = $"{id:N}@caemanager.local",
                    NormalizedUserName = $"{id:N}@CAEMANAGER.LOCAL",
                    Email = $"{id:N}@caemanager.local",
                    NormalizedEmail = $"{id:N}@CAEMANAGER.LOCAL",
                    NombreCompleto = rol,
                    EmailConfirmed = true,
                    SecurityStamp = Guid.NewGuid().ToString(),
                    ConcurrencyStamp = Guid.NewGuid().ToString(),
                });
                contexto.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = roles[rol] });
            }

            Cuenta(_administrador, _propietario.Id, Roles.Administrador);
            Cuenta(_direccion, _propietario.Id, Roles.DireccionCae);
            Cuenta(_consulta, _propietario.Id, Roles.Consulta);
            Cuenta(_gestorSinCartera, _propietario.Id, Roles.GestorCae);
            Cuenta(_gestorBajoOperacionAcotada, _propietario.Id, Roles.GestorCae);
            // La cuenta del Gestor CAE del Operador CAE externo es GestorCae en SU organización: el
            // rol con el que opera aquí lo da la Asignación de Operador Delegado.
            Cuenta(_gestorExterno, _operadorExterno.Id, Roles.GestorCae);

            var clienteA = Empresa.CrearComoCliente("Cliente empresarial A", "B10380186", false, null, null);
            var clienteB = Empresa.CrearComoCliente("Cliente empresarial B", "B10380202", false, null, null);
            var propia = new Empresa("Empresa propia", "B10380194");
            var subcontrata = Empresa.CrearComoSubcontrata("Subcontrata", null, "Estandar");
            contexto.Empresas.AddRange(clienteA, clienteB, propia, subcontrata);

            var centroA = new Centro(clienteA.Id, propia.Id, "Centro del Cliente A");
            var centroB = new Centro(clienteB.Id, propia.Id, "Centro del Cliente B");
            contexto.Centros.AddRange(centroA, centroB);

            var dePropia = Trabajador.DeEmpresa(propia.Id, "Nora", "Vidal", "12345678Z");
            var deSubcontrata = Trabajador.DeSubcontrata(subcontrata.Id, "Leo", "Mas", "11111111H");
            var deSubcontrataEnB = Trabajador.DeSubcontrata(subcontrata.Id, "Iker", "Sanz", "87654321X");
            contexto.Trabajadores.AddRange(dePropia, deSubcontrata, deSubcontrataEnB);
            await contexto.SaveChangesAsync();

            contexto.Asignaciones.Add(new Asignacion(deSubcontrataEnB.Id, centroB.Id, new DateOnly(2026, 1, 1)));

            var proyecto = Proyecto.Crear(clienteA.Id, centroA.Id, "Reforma nave", Inicio, null, null);
            contexto.Proyectos.Add(proyecto);
            contexto.ProyectosTecnicos.AddRange(
                new ProyectoTecnico(proyecto.Id, dePropia.Id, Inicio),
                new ProyectoTecnico(proyecto.Id, deSubcontrata.Id, Inicio),
                new ProyectoTecnico(proyecto.Id, deSubcontrataEnB.Id, Inicio));

            // Lo único que el producto crea: la raíz, la operación externa universal y carteras del
            // Tenant entero.
            var raiz = AsignacionOperacion.Raiz(_propietario.Id, ServicioCae.Outbound, ahora.AddDays(-1), ahora);
            var externa = AsignacionOperacion.Externa(
                _propietario.Id, _operadorExterno.Id, ServicioCae.Outbound, AmbitoAsignacion.Universal,
                vigenciaDesde: ahora.AddDays(-1), vigenciaHasta: null, ahora);
            // La operación externa nace amparada por su delegación de Operador CAE externo (EF inserta la delegación antes).
            var delegacion = new DelegacionTenant(_operadorExterno.Id, _propietario.Id);
            contexto.DelegacionesTenant.Add(delegacion);
            contexto.AsignacionesOperacion.Add(raiz);
            OperacionExternaAmparada.Agregar(contexto, externa, delegacion);
            contexto.AsignacionesCartera.Add(AsignacionCartera.Externa(
                externa, _gestorExterno, Roles.GestorCae, AmbitoAsignacion.Universal, ahora.AddDays(-1), vigenciaHasta: null, ahora));

            contexto.AsignacionesOperadorDelegadoConRevocadas.Add(
                new AsignacionOperadorDelegado(delegacion.Id, _gestorExterno, Roles.GestorCae));

            // Una Asignación de Operación acotada al Cliente empresarial A con la Asignación de
            // Cartera del Tenant entero de un Gestor CAE.
            var acotada = AsignacionOperacion.Interna(
                _propietario.Id, ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(clienteA.Id), ahora.AddDays(-1), null, ahora);
            contexto.AsignacionesOperacion.Add(acotada);
            contexto.AsignacionesCartera.Add(AsignacionCartera.Interna(
                acotada, _gestorBajoOperacionAcotada, AmbitoAsignacion.Universal, ahora.AddDays(-1), vigenciaHasta: null, ahora));

            await contexto.SaveChangesAsync();

            _clienteA = clienteA.Id;
            _proyectoA = proyecto.Id;
            _tecnicoDeLaEmpresaPropia = dePropia.Id;
            _tecnicoDeSubcontrataSinAsignacion = deSubcontrata.Id;
            _tecnicoDeSubcontrataAsignadoAOtroCliente = deSubcontrataEnB.Id;
        }

        await using (var contexto = ContextoDeSiembra(_otroPropietario.Id))
        {
            var cliente = Empresa.CrearComoCliente("Cliente empresarial del otro Tenant", "B10380186", false, null, null);
            var propia = new Empresa("Empresa propia del otro Tenant", "B10380194");
            contexto.Empresas.AddRange(cliente, propia);
            var centro = new Centro(cliente.Id, propia.Id, "Centro del otro Tenant");
            contexto.Centros.Add(centro);
            var trabajador = Trabajador.DeEmpresa(propia.Id, "Ada", "Roca", "12345678Z");
            contexto.Trabajadores.Add(trabajador);
            await contexto.SaveChangesAsync();

            var proyecto = Proyecto.Crear(cliente.Id, centro.Id, "Proyecto del otro Tenant", Inicio, null, null);
            contexto.Proyectos.Add(proyecto);
            contexto.ProyectosTecnicos.Add(new ProyectoTecnico(proyecto.Id, trabajador.Id, Inicio));
            await contexto.SaveChangesAsync();

            _clienteDelOtroTenant = cliente.Id;
            _proyectoDelOtroTenant = proyecto.Id;
        }
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    private Guid[] LosTresTecnicos =>
        [_tecnicoDeLaEmpresaPropia, _tecnicoDeSubcontrataSinAsignacion, _tecnicoDeSubcontrataAsignadoAOtroCliente];

    // ── La invariante ─────────────────────────────────────────────────────

    [Fact]
    public async Task El_Gestor_CAE_del_Operador_CAE_externo_con_cartera_tiene_en_su_alcance_a_todos_los_tecnicos_que_se_le_nombran()
    {
        var lectura = await LeerAsync(_gestorExterno, Roles.GestorCae, _operadorExterno.Id);

        lectura.NombradosEnLaLista.Should().BeEquivalentTo(LosTresTecnicos);
        lectura.NombradosEnElPanel.Should().BeEquivalentTo(LosTresTecnicos);
        lectura.TecnicosActivosEnDetalle.Should().Be(LosTresTecnicos.Length);

        // Lista explícita, no null: la cartera es autoridad de Operación. Si fuera null, el «dentro
        // del alcance» de abajo no estaría midiendo nada.
        lectura.TrabajadoresVisibles.Should().NotBeNull();
        lectura.NombradosEnLaLista.Except(lectura.TrabajadoresVisibles!).Should().BeEmpty(
            "la cartera del Tenant entero alcanza a todos los Trabajadores, también al de Subcontrata sin Asignación");
        lectura.NombradosEnElPanel.Except(lectura.TrabajadoresVisibles!).Should().BeEmpty();
    }

    public static TheoryData<string> RolesDeAlcanceTotalDelTenantPropietario =>
        new() { Roles.Administrador, Roles.DireccionCae, Roles.Consulta };

    [Theory]
    [MemberData(nameof(RolesDeAlcanceTotalDelTenantPropietario))]
    public async Task Los_roles_de_alcance_total_del_Tenant_propietario_ven_a_los_tecnicos_sin_restriccion(string rol)
    {
        var cuenta = rol switch
        {
            Roles.Administrador => _administrador,
            Roles.DireccionCae => _direccion,
            _ => _consulta,
        };

        var lectura = await LeerAsync(cuenta, rol, _propietario.Id);

        lectura.NombradosEnLaLista.Should().BeEquivalentTo(LosTresTecnicos);
        lectura.NombradosEnElPanel.Should().BeEquivalentTo(LosTresTecnicos);
        lectura.TecnicosActivosEnDetalle.Should().Be(LosTresTecnicos.Length);
        lectura.TrabajadoresVisibles.Should().BeNull("sin restricción dentro del Tenant propietario");
    }

    // ── Quien no ve el Proyecto no recibe a sus técnicos ──────────────────

    [Fact]
    public async Task Un_Gestor_CAE_sin_cartera_vigente_no_recibe_tecnicos_ni_por_la_lista_ni_pidiendo_el_Proyecto_por_su_id()
    {
        var lectura = await LeerAsync(_gestorSinCartera, Roles.GestorCae, _propietario.Id);

        lectura.ProyectosEnLaLista.Should().BeEmpty();
        lectura.NombradosEnElPanel.Should().BeEmpty(
            "ObtenerTecnicosProyectoQuery aplica el alcance del Proyecto por sí misma, no depende de que el " +
            "componente haya pedido antes el detalle (control positivo: los tests de arriba reciben tres)");
        lectura.TrabajadoresVisibles.Should().BeEmpty();
    }

    [Fact]
    public async Task Los_tecnicos_de_un_Proyecto_de_otro_Tenant_no_se_nombran_bajo_RLS()
    {
        await using var contexto = ContextoRuntime(_gestorExterno, Roles.GestorCae, _operadorExterno.Id);
        var alcance = Alcance(contexto, _gestorExterno, Roles.GestorCae, _operadorExterno.Id);

        var panel = await new ObtenerTecnicosProyectoQueryHandler(contexto, contexto, alcance)
            .Handle(new ObtenerTecnicosProyectoQuery(_proyectoDelOtroTenant), CancellationToken.None);
        var lista = await new ObtenerProyectosQueryHandler(contexto, contexto, contexto, contexto, alcance, new CalculoEstadoDocumentalService(contexto, contexto, contexto))
            .Handle(new ObtenerProyectosQuery(_clienteDelOtroTenant), CancellationToken.None);
        // Sin Cliente empresarial la lista es la de todos los del Tenant en el que se opera: tampoco por ahí.
        var listaDeTodos = await new ObtenerProyectosQueryHandler(contexto, contexto, contexto, contexto, alcance, new CalculoEstadoDocumentalService(contexto, contexto, contexto))
            .Handle(new ObtenerProyectosQuery(TamanoPagina: 100), CancellationToken.None);

        panel.Should().BeEmpty();
        lista.Elementos.Should().BeEmpty();
        listaDeTodos.Elementos.Select(p => p.Id).Should().Equal(_proyectoA);
        // La fila no llega a la conexión de runtime: no es solo que el handler la descarte.
        (await contexto.ProyectosTecnicos.IgnoreQueryFilters().CountAsync(pt => pt.ProyectoId == _proyectoDelOtroTenant))
            .Should().Be(0, "RLS acota la conexión al Tenant propietario en el que se opera");

        // Control positivo: el técnico del otro Tenant existe y su propio Tenant lo ve.
        await using var siembra = ContextoDeSiembra(_otroPropietario.Id);
        (await siembra.ProyectosTecnicos.CountAsync(pt => pt.ProyectoId == _proyectoDelOtroTenant)).Should().Be(1);
    }

    [Fact]
    public async Task El_detalle_y_el_repositorio_excluyen_al_tecnico_si_su_Trabajador_tiene_baja_logica()
    {
        Guid asignacionOculta;
        await using (var siembra = ContextoDeSiembra(_propietario.Id))
        {
            asignacionOculta = await siembra.ProyectosTecnicos
                .Where(pt => pt.ProyectoId == _proyectoA && pt.TrabajadorId == _tecnicoDeSubcontrataSinAsignacion)
                .Select(pt => pt.Id).SingleAsync();
            var trabajador = await siembra.Trabajadores.SingleAsync(t => t.Id == _tecnicoDeSubcontrataSinAsignacion);
            trabajador.MarcarComoEliminado(_administrador);
            await siembra.SaveChangesAsync();
        }

        var lectura = await LeerAsync(_administrador, Roles.Administrador, _propietario.Id);

        lectura.TrabajadoresVisibles.Should().BeNull();
        lectura.NombradosEnLaLista.Should().BeEquivalentTo([_tecnicoDeLaEmpresaPropia, _tecnicoDeSubcontrataAsignadoAOtroCliente]);
        lectura.TecnicosActivosEnDetalle.Should().Be(lectura.NombradosEnLaLista.Count);

        await using var contexto = ContextoRuntime(_administrador, Roles.Administrador, _propietario.Id);
        (await contexto.ProyectosTecnicos.AnyAsync(pt => pt.Id == asignacionOculta && pt.FechaBaja == null)).Should().BeTrue();
        var repositorio = new ProyectoTecnicoRepository(contexto);
        (await repositorio.ObtenerPorIdAsync(asignacionOculta)).Should().BeNull();

        var asignacionVisible = await contexto.ProyectosTecnicos
            .Where(pt => pt.ProyectoId == _proyectoA && pt.TrabajadorId == _tecnicoDeLaEmpresaPropia)
            .Select(pt => pt.Id).SingleAsync();
        var tecnicoVisible = await repositorio.ObtenerPorIdAsync(asignacionVisible);
        tecnicoVisible.Should().NotBeNull();
        tecnicoVisible!.Id.Should().Be(asignacionVisible);
    }

    [Fact]
    public async Task Una_operacion_acotada_conserva_el_Proyecto_y_solo_nombra_y_cuenta_al_Trabajador_visible()
    {
        var lectura = await LeerAsync(_gestorBajoOperacionAcotada, Roles.GestorCae, _propietario.Id);

        // Ve el Proyecto del Cliente empresarial A, y de sus técnicos solo alcanza al de la Empresa
        // propia: los dos de la Subcontrata no tienen Asignación en ningún Centro de A.
        lectura.ProyectosEnLaLista.Should().Equal(_proyectoA);
        lectura.TrabajadoresVisibles.Should().BeEquivalentTo([_tecnicoDeLaEmpresaPropia]);

        lectura.NombradosEnLaLista.Should().Equal(_tecnicoDeLaEmpresaPropia);
        lectura.NombradosEnElPanel.Should().Equal(_tecnicoDeLaEmpresaPropia);
        lectura.TecnicosActivosEnDetalle.Should().Be(1);
    }

    /// <summary>
    /// Cerrar a mano da de baja a todos los técnicos del Proyecto, también a los que quien cierra no alcanza en su cartera, y
    /// reabrir los reactiva. Con los repositorios reales y RLS: una baja previa, el Proyecto de otro Tenant y la Asignación
    /// al Centro no cambian.
    /// </summary>
    [Fact]
    public async Task Cerrar_da_de_baja_a_todos_los_tecnicos_y_reabrir_los_reactiva_bajo_una_operacion_acotada()
    {
        var bajaPrevia = Inicio.AddDays(4);
        await using (var siembra = ContextoDeSiembra(_propietario.Id))
        {
            var previo = await siembra.ProyectosTecnicos
                .SingleAsync(pt => pt.ProyectoId == _proyectoA && pt.TrabajadorId == _tecnicoDeSubcontrataSinAsignacion);
            previo.DarDeBaja(bajaPrevia);
            await siembra.SaveChangesAsync();
        }

        async Task<Dictionary<Guid, (DateOnly? Baja, MotivoBajaProyectoTecnico? Motivo)>> BajasAsync(Guid tenant, Guid proyecto)
        {
            await using var lectura = ContextoDeSiembra(tenant);
            return await lectura.ProyectosTecnicos.AsNoTracking().Where(pt => pt.ProyectoId == proyecto)
                .ToDictionaryAsync(pt => pt.TrabajadorId, pt => (pt.FechaBaja, pt.MotivoBaja));
        }

        var cierre = Inicio.AddDays(30);
        // Un solo contexto para cerrar y reabrir, como el circuito de Blazor Server: los repositorios releen lo rastreado.
        await using var contexto = ContextoRuntime(_gestorBajoOperacionAcotada, Roles.GestorCae, _propietario.Id);
        var alcance = Alcance(contexto, _gestorBajoOperacionAcotada, Roles.GestorCae, _propietario.Id);
        (await alcance.ObtenerTrabajadorIdsVisiblesAsync()).Should().Equal([_tecnicoDeLaEmpresaPropia], "precondición: su cartera no alcanza a los demás técnicos");
        var proyectos = new ProyectoRepository(contexto);
        var tecnicos = new ProyectoTecnicoRepository(contexto);

        (await new CerrarProyectoCommandHandler(proyectos, tecnicos, alcance, contexto)
            .Handle(new CerrarProyectoCommand(_proyectoA, cierre), CancellationToken.None)).EsExitoso.Should().BeTrue();

        var cerrado = await BajasAsync(_propietario.Id, _proyectoA);
        cerrado[_tecnicoDeLaEmpresaPropia].Should().Be(((DateOnly?)cierre, (MotivoBajaProyectoTecnico?)MotivoBajaProyectoTecnico.CierreDelProyecto));
        cerrado[_tecnicoDeSubcontrataAsignadoAOtroCliente].Should().Be(((DateOnly?)cierre, (MotivoBajaProyectoTecnico?)MotivoBajaProyectoTecnico.CierreDelProyecto));
        cerrado[_tecnicoDeSubcontrataSinAsignacion].Should().Be(((DateOnly?)bajaPrevia, (MotivoBajaProyectoTecnico?)MotivoBajaProyectoTecnico.Desasignado));
        (await BajasAsync(_otroPropietario.Id, _proyectoDelOtroTenant)).Values.Should().OnlyContain(b => b.Baja == null);
        await using (var lectura = ContextoDeSiembra(_propietario.Id))
            (await lectura.Asignaciones.AsNoTracking().SingleAsync(a => a.TrabajadorId == _tecnicoDeSubcontrataAsignadoAOtroCliente))
                .FechaBaja.Should().BeNull("la Asignación al Centro es otra relación");

        (await new CerrarProyectoCommandHandler(proyectos, tecnicos, alcance, contexto)
            .Handle(new CerrarProyectoCommand(_proyectoDelOtroTenant, cierre), CancellationToken.None))
            .Error.Codigo.Should().Be("Proyecto.NoEncontrado");

        (await new ReabrirProyectoCommandHandler(proyectos, tecnicos, alcance, contexto,
                new TransaccionDeComando(contexto, alcance), new CandadoTrabajador(contexto, alcance))
            .Handle(new ReabrirProyectoCommand(_proyectoA), CancellationToken.None)).EsExitoso.Should().BeTrue();

        var reabierto = await BajasAsync(_propietario.Id, _proyectoA);
        reabierto[_tecnicoDeLaEmpresaPropia].Baja.Should().BeNull();
        reabierto[_tecnicoDeSubcontrataAsignadoAOtroCliente].Baja.Should().BeNull();
        reabierto[_tecnicoDeSubcontrataSinAsignacion].Baja.Should().Be(bajaPrevia);
    }

    /// <summary>
    /// Al reabrir no vuelve el técnico cuyo Trabajador se eliminó mientras el Proyecto estuvo cerrado, ni el que ya tiene otra
    /// fila activa (el índice único de activos lo rechazaría y con él la reapertura entera).
    /// </summary>
    [Fact]
    public async Task Reabrir_no_reactiva_a_un_Trabajador_eliminado_ni_duplica_a_un_tecnico_activo()
    {
        var cierre = Inicio.AddDays(30);
        await using (var siembra = ContextoDeSiembra(_propietario.Id))
        {
            (await siembra.Proyectos.SingleAsync(p => p.Id == _proyectoA)).Cerrar(cierre);
            foreach (var tecnico in await siembra.ProyectosTecnicos.Where(pt => pt.ProyectoId == _proyectoA).ToListAsync())
                tecnico.DarDeBajaPorCierre(cierre, MotivoBajaProyectoTecnico.CierreDelProyecto);
            await siembra.SaveChangesAsync();
            (await siembra.Trabajadores.SingleAsync(t => t.Id == _tecnicoDeSubcontrataSinAsignacion)).MarcarComoEliminado(_administrador);
            siembra.ProyectosTecnicos.Add(new ProyectoTecnico(_proyectoA, _tecnicoDeSubcontrataAsignadoAOtroCliente, cierre));
            await siembra.SaveChangesAsync();
        }

        await using (var contexto = ContextoRuntime(_administrador, Roles.Administrador, _propietario.Id))
        {
            var alcance = Alcance(contexto, _administrador, Roles.Administrador, _propietario.Id);
            (await new ReabrirProyectoCommandHandler(new ProyectoRepository(contexto), new ProyectoTecnicoRepository(contexto),
                    alcance, contexto, new TransaccionDeComando(contexto, alcance), new CandadoTrabajador(contexto, alcance))
                .Handle(new ReabrirProyectoCommand(_proyectoA), CancellationToken.None)).EsExitoso.Should().BeTrue();
        }

        await using var lectura = ContextoDeSiembra(_propietario.Id);
        (await lectura.ProyectosTecnicos.AsNoTracking().Where(pt => pt.ProyectoId == _proyectoA && pt.FechaBaja == null)
            .Select(pt => pt.TrabajadorId).ToListAsync())
            .Should().BeEquivalentTo([_tecnicoDeLaEmpresaPropia, _tecnicoDeSubcontrataAsignadoAOtroCliente]);
        (await lectura.ProyectosTecnicos.AsNoTracking()
            .AnyAsync(pt => pt.ProyectoId == _proyectoA && pt.MotivoBaja == MotivoBajaProyectoTecnico.CierreDelProyecto))
            .Should().BeFalse("la reapertura no deja ninguna baja marcada como del cierre");
    }

    /// <summary>
    /// El Trabajador se elimina con el Proyecto cerrado y se restaura y se vuelve a asignar con él abierto: cerrar y reabrir
    /// otra vez reactiva solo su última fila. Con las dos, el índice único de activos rechazaría la reapertura.
    /// </summary>
    [Fact]
    public async Task Un_Trabajador_restaurado_y_asignado_de_nuevo_no_impide_reabrir_el_Proyecto()
    {
        async Task MarcarTrabajadorAsync(bool eliminado)
        {
            await using var siembra = ContextoDeSiembra(_propietario.Id);
            var trabajador = await siembra.Trabajadores.IgnoreQueryFilters().SingleAsync(t => t.Id == _tecnicoDeLaEmpresaPropia);
            if (eliminado) trabajador.MarcarComoEliminado(_administrador);
            else trabajador.Restaurar();
            await siembra.SaveChangesAsync();
        }

        async Task EjecutarAsync(bool cerrar)
        {
            await using var contexto = ContextoRuntime(_administrador, Roles.Administrador, _propietario.Id);
            var alcance = Alcance(contexto, _administrador, Roles.Administrador, _propietario.Id);
            var resultado = cerrar
                ? await new CerrarProyectoCommandHandler(new ProyectoRepository(contexto), new ProyectoTecnicoRepository(contexto), alcance, contexto)
                    .Handle(new CerrarProyectoCommand(_proyectoA, Inicio.AddDays(30)), CancellationToken.None)
                : await new ReabrirProyectoCommandHandler(new ProyectoRepository(contexto), new ProyectoTecnicoRepository(contexto),
                        alcance, contexto, new TransaccionDeComando(contexto, alcance), new CandadoTrabajador(contexto, alcance))
                    .Handle(new ReabrirProyectoCommand(_proyectoA), CancellationToken.None);
            resultado.EsExitoso.Should().BeTrue();
        }

        await EjecutarAsync(cerrar: true);
        await MarcarTrabajadorAsync(eliminado: true);
        await EjecutarAsync(cerrar: false);
        await MarcarTrabajadorAsync(eliminado: false);
        await using (var siembra = ContextoDeSiembra(_propietario.Id))
        {
            siembra.ProyectosTecnicos.Add(new ProyectoTecnico(_proyectoA, _tecnicoDeLaEmpresaPropia, Inicio.AddDays(40)));
            await siembra.SaveChangesAsync();
        }
        await EjecutarAsync(cerrar: true);
        await EjecutarAsync(cerrar: false);

        await using var lectura = ContextoDeSiembra(_propietario.Id);
        (await lectura.ProyectosTecnicos.AsNoTracking()
            .Where(pt => pt.ProyectoId == _proyectoA && pt.TrabajadorId == _tecnicoDeLaEmpresaPropia && pt.FechaBaja == null)
            .Select(pt => pt.FechaAlta).ToListAsync())
            .Should().Equal(Inicio.AddDays(40));
    }

    /// <summary>
    /// El contexto del circuito ya tenía rastreados a los técnicos cuando otra persona dio de baja a uno; además, el
    /// Trabajador de otro está eliminado. El cierre respeta la baja ajena y no deja a ninguno activo.
    /// </summary>
    [Fact]
    public async Task Cerrar_relee_lo_rastreado_y_alcanza_al_tecnico_de_un_Trabajador_eliminado()
    {
        await using var contexto = ContextoRuntime(_administrador, Roles.Administrador, _propietario.Id);
        (await contexto.ProyectosTecnicos.Where(pt => pt.ProyectoId == _proyectoA).ToListAsync()).Should().HaveCount(3);

        var bajaAjena = Inicio.AddDays(4);
        var altaCorregida = Inicio.AddDays(35);
        await using (var otra = ContextoDeSiembra(_propietario.Id))
        {
            (await otra.ProyectosTecnicos.SingleAsync(pt => pt.ProyectoId == _proyectoA && pt.TrabajadorId == _tecnicoDeLaEmpresaPropia))
                .DarDeBaja(bajaAjena);
            (await otra.Trabajadores.SingleAsync(t => t.Id == _tecnicoDeSubcontrataSinAsignacion)).MarcarComoEliminado(_administrador);
            await otra.SaveChangesAsync();
            await otra.ProyectosTecnicos
                .Where(pt => pt.ProyectoId == _proyectoA && pt.TrabajadorId == _tecnicoDeSubcontrataAsignadoAOtroCliente)
                .ExecuteUpdateAsync(c => c.SetProperty(pt => pt.FechaAlta, altaCorregida));
        }

        (await new CerrarProyectoCommandHandler(new ProyectoRepository(contexto), new ProyectoTecnicoRepository(contexto),
                Alcance(contexto, _administrador, Roles.Administrador, _propietario.Id), contexto)
            .Handle(new CerrarProyectoCommand(_proyectoA, Inicio.AddDays(30)), CancellationToken.None)).EsExitoso.Should().BeTrue();

        await using var lectura = ContextoDeSiembra(_propietario.Id);
        var bajas = await lectura.ProyectosTecnicos.AsNoTracking().Where(pt => pt.ProyectoId == _proyectoA)
            .ToDictionaryAsync(pt => pt.TrabajadorId, pt => pt.FechaBaja);
        bajas[_tecnicoDeLaEmpresaPropia].Should().Be(bajaAjena);
        bajas[_tecnicoDeSubcontrataSinAsignacion].Should().Be(Inicio.AddDays(30));
        bajas[_tecnicoDeSubcontrataAsignadoAOtroCliente].Should().Be(altaCorregida, "la baja se calcula con el alta vigente, no con la rastreada");
    }

    /// <summary>
    /// El contexto de quien reabre rastreaba a los técnicos activos y el Proyecto lo cerró otra persona. Además hay dos bajas
    /// del cierre del mismo Trabajador: vuelve solo la de alta más reciente.
    /// </summary>
    [Fact]
    public async Task Reabrir_relee_lo_rastreado_y_devuelve_una_sola_fila_por_Trabajador()
    {
        await using var contexto = ContextoRuntime(_administrador, Roles.Administrador, _propietario.Id);
        (await contexto.ProyectosTecnicos.Where(pt => pt.ProyectoId == _proyectoA).ToListAsync()).Should().HaveCount(3);

        var cierre = Inicio.AddDays(30);
        await using (var otra = ContextoDeSiembra(_propietario.Id))
        {
            (await otra.Proyectos.SingleAsync(p => p.Id == _proyectoA)).Cerrar(cierre);
            foreach (var tecnico in await otra.ProyectosTecnicos.Where(pt => pt.ProyectoId == _proyectoA).ToListAsync())
                tecnico.DarDeBajaPorCierre(cierre, MotivoBajaProyectoTecnico.CierreDelProyecto);
            var repetida = new ProyectoTecnico(_proyectoA, _tecnicoDeLaEmpresaPropia, Inicio.AddDays(10));
            repetida.DarDeBajaPorCierre(cierre, MotivoBajaProyectoTecnico.CierreDelProyecto);
            otra.ProyectosTecnicos.Add(repetida);
            await otra.SaveChangesAsync();
        }

        var alcance = Alcance(contexto, _administrador, Roles.Administrador, _propietario.Id);
        (await new ReabrirProyectoCommandHandler(new ProyectoRepository(contexto), new ProyectoTecnicoRepository(contexto),
                alcance, contexto, new TransaccionDeComando(contexto, alcance), new CandadoTrabajador(contexto, alcance))
            .Handle(new ReabrirProyectoCommand(_proyectoA), CancellationToken.None)).EsExitoso.Should().BeTrue();

        await using var lectura = ContextoDeSiembra(_propietario.Id);
        var activas = await lectura.ProyectosTecnicos.AsNoTracking()
            .Where(pt => pt.ProyectoId == _proyectoA && pt.FechaBaja == null).ToListAsync();
        activas.Select(pt => pt.TrabajadorId).Should().BeEquivalentTo(LosTresTecnicos);
        activas.Single(pt => pt.TrabajadorId == _tecnicoDeLaEmpresaPropia).FechaAlta.Should().Be(Inicio.AddDays(10));
    }

    // ── Arnés ─────────────────────────────────────────────────────────────

    private sealed record Lectura(
        IReadOnlyList<Guid> ProyectosEnLaLista,
        IReadOnlyList<Guid> NombradosEnLaLista,
        IReadOnlyList<Guid> NombradosEnElPanel,
        IReadOnlyList<Guid>? TrabajadoresVisibles,
        int? TecnicosActivosEnDetalle);

    /// <summary>Las lecturas del Proyecto y el ámbito efectivo de Trabajadores, con la misma cuenta.</summary>
    private async Task<Lectura> LeerAsync(Guid usuarioId, string rol, Guid tenantOrigen)
    {
        await using var contexto = ContextoRuntime(usuarioId, rol, tenantOrigen);
        var alcance = Alcance(contexto, usuarioId, rol, tenantOrigen);

        var lista = (await new ObtenerProyectosQueryHandler(contexto, contexto, contexto, contexto, alcance, new CalculoEstadoDocumentalService(contexto, contexto, contexto))
            .Handle(new ObtenerProyectosQuery(_clienteA), CancellationToken.None)).Elementos;
        var panel = await new ObtenerTecnicosProyectoQueryHandler(contexto, contexto, alcance)
            .Handle(new ObtenerTecnicosProyectoQuery(_proyectoA), CancellationToken.None);
        var detalle = await new ObtenerProyectoPorIdQueryHandler(
                contexto, contexto, contexto, contexto, contexto, alcance, PoliticaNotaInternaPruebas.Con(rol))
            .Handle(new ObtenerProyectoPorIdQuery(_proyectoA), CancellationToken.None);

        return new Lectura(
            lista.Select(p => p.Id).ToList(),
            lista.SelectMany(p => p.TecnicosActivos).Select(t => t.TrabajadorId).ToList(),
            panel.Select(t => t.TrabajadorId).ToList(),
            await alcance.ObtenerTrabajadorIdsVisiblesAsync(),
            detalle?.TecnicosActivos);
    }

    private AlcanceDatosService Alcance(CaeManagerDbContext contexto, Guid usuarioId, string rol, Guid tenantOrigen) =>
        new(contexto, new CurrentUserServiceFalso(usuarioId, rol, tenantOrigenId: tenantOrigen),
            new TenantActualAmbiental { TenantId = _propietario.Id }, new SesionPrivilegiadaAusente());

    /// <summary>Conexión de <c>cae_app_runtime</c> operando en el Tenant propietario: RLS aplica.</summary>
    private CaeManagerDbContext ContextoRuntime(Guid usuarioId, string rol, Guid tenantOrigen)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = _propietario.Id };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion),
                npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(
                new TenantSelladoInterceptor(tenantActual),
                new TenantRlsConnectionInterceptor(
                    tenantActual, new SinTenantSeleccionado(),
                    new CurrentUserServiceFalso(usuarioId, rol, tenantOrigenId: tenantOrigen),
                    BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new ConcurrenciaOptimistaInterceptor())
            .Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }

    private CaeManagerDbContext ContextoDeSiembra(Guid tenantId)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = tenantId };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
