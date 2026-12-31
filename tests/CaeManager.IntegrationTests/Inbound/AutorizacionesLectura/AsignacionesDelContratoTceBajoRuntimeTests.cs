using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerAsignacionesContratoAcceso;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;
using CaeManager.IntegrationTests.Operaciones;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// Asignaciones confirmables, lectura del Tenant TCE, bajo <c>cae_app_runtime</c> con contexto firmado:
/// solo la reserva y la <c>_v2</c> con su testigo, que son las que llama su lector
/// (<see cref="LectorAsignacionesContratoTceEnBase"/>). TCE es el
/// Tenant del Cliente empresarial y dueño del contrato de acceso; TEC, el Tenant de la Empresa contratista, propietario de los
/// Trabajadores y de las asignaciones; OTRO_TCE, un tercer Tenant con su propio contrato vinculado con TEC. La siembra abre el
/// gate C1 a C3 para los dos Tenants TCE y asigna Ana, Luis y Eva al contrato de TCE (y Ana también al de OTRO_TCE); las
/// asignaciones nacen por confirmar y cada prueba decide por la función del Tenant TCE.
/// </summary>
public class AsignacionesDelContratoTceBajoRuntimeTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tce = new("Tenant del Cliente empresarial");
    private readonly Tenant _tec = new("Tenant de la Empresa contratista");
    private readonly Tenant _otroTce = new("Tenant de otro Cliente empresarial");
    private readonly Guid _gestorTce = Guid.NewGuid();
    private readonly Guid _adminTec = Guid.NewGuid();
    private readonly Guid _adminOtroTce = Guid.NewGuid();
    private readonly Guid _otroGestorTce = Guid.NewGuid();
    private readonly DateOnly _hoy = DiaDeNegocio.Hoy();

    private const string Pagador = "cus_PagadorAsignacionesDelContratoTce";

    private Guid _contrato;
    private Guid _deOtroTce;
    private Guid _ana;
    private Guid _luis;
    private Guid _eva;
    private Guid _anaEnOtroTce;
    private Guid _trabajadorAna;
    private Guid _trabajadorLuis;
    private Guid _trabajadorEva;

    public async Task InitializeAsync()
    {
        await using (var contexto = Contexto(_tce.Id))
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.AddRange(_tce, _tec, _otroTce);
            var roles = await contexto.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
            Cuenta(contexto, _gestorTce, _tce.Id, roles[Roles.GestorCae]);
            Cuenta(contexto, _adminTec, _tec.Id, roles[Roles.Administrador]);
            Cuenta(contexto, _adminOtroTce, _otroTce.Id, roles[Roles.Administrador]);
            Cuenta(contexto, _otroGestorTce, _tce.Id, roles[Roles.GestorCae]);
            _contrato = await ContratoVinculadoAsync(contexto, "Cliente empresarial propia", "B10380186", "Centro de trabajo");
        }

        await using (var contexto = Contexto(_otroTce.Id))
            _deOtroTce = await ContratoVinculadoAsync(contexto, "Empresa propia de OTRO_TCE", "B10380210", "Centro de OTRO_TCE");

        await using (var contexto = Contexto(_tec.Id))
        {
            var propia = new Empresa("Empresa contratista", "B10380194");
            contexto.Empresas.Add(propia);
            await contexto.SaveChangesAsync();
            var trabajadores = new[]
            {
                Trabajador.DeEmpresa(propia.Id, "Ana", "Pérez", "12345678Z"),
                Trabajador.DeEmpresa(propia.Id, "Luis", "García", "00000000T"),
                Trabajador.DeEmpresa(propia.Id, "Eva", "Ruiz", "00000001R"),
            };
            contexto.Trabajadores.AddRange(trabajadores);
            contexto.ProductosContratados.Add(LineaInboundVigente());
            await contexto.SaveChangesAsync();
            (_trabajadorAna, _trabajadorLuis, _trabajadorEva) = (trabajadores[0].Id, trabajadores[1].Id, trabajadores[2].Id);
        }

        // TEC, bajo el runtime: consiente, confirma a TCE y a OTRO_TCE, y asigna. Las asignaciones nacen por confirmar.
        await using (var contexto = Contexto(_tec.Id, _adminTec))
        {
            contexto.ConsentimientosLecturaDocumental.Add(ConsentimientoLecturaDocumental.Otorgar(_adminTec, "v1", DateTime.UtcNow));
            contexto.ConfirmacionesTenantTce.AddRange(
                ConfirmacionTenantTce.Confirmar(_tce.Id, _adminTec, DateTime.UtcNow),
                ConfirmacionTenantTce.Confirmar(_otroTce.Id, _adminTec, DateTime.UtcNow));
            var centro = await CentroDelContratoAsync(_contrato);
            AsignacionTrabajadorContratoAcceso Asignar(Guid tce, Guid contrato, Guid centroId, Guid trabajador)
            {
                var a = AsignacionTrabajadorContratoAcceso.Asignar(tce, contrato, centroId, trabajador, _adminTec, DateTime.UtcNow);
                contexto.AsignacionesTrabajadorContratoAcceso.Add(a);
                return a;
            }

            _ana = Asignar(_tce.Id, _contrato, centro, _trabajadorAna).Id;
            _luis = Asignar(_tce.Id, _contrato, centro, _trabajadorLuis).Id;
            _eva = Asignar(_tce.Id, _contrato, centro, _trabajadorEva).Id;
            _anaEnOtroTce = Asignar(_otroTce.Id, _deOtroTce, await CentroDelContratoAsync(_deOtroTce), _trabajadorAna).Id;
            await contexto.SaveChangesAsync();
        }
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    private async Task<int> PendientesAsync()
    {
        await using var contexto = Contexto(_tce.Id, _gestorTce);
        return await new ContadorAsignacionesPendientesTceEnBase().ContarAsync(
            contexto.ContratosAcceso.Select(c => c.Id), CancellationToken.None);
    }

    [Fact]
    public async Task Sin_contratos_visibles_devuelve_cero_con_y_sin_pendientes_en_otros_contratos()
    {
        await using var contexto = Contexto(_tce.Id, _gestorTce);
        await using var otro = Contexto(_otroTce.Id, _adminOtroTce);
        var contador = new ContadorAsignacionesPendientesTceEnBase();
        var centroSinContratos = Guid.NewGuid();
        var visibles = contexto.ContratosAcceso.Where(c => c.CentroId == centroSinContratos).Select(c => c.Id);
        var delOtroTce = otro.ContratosAcceso.Select(c => c.Id);

        (await PendientesAsync()).Should().Be(3);
        (await contador.ContarAsync(delOtroTce, CancellationToken.None)).Should().Be(1);
        (await contador.ContarAsync(visibles, CancellationToken.None)).Should().Be(0);

        await using (var tec = Contexto(_tec.Id, _adminTec))
        {
            foreach (var asignacion in await tec.AsignacionesTrabajadorContratoAcceso.ToListAsync())
                asignacion.Retirar(_adminTec, DateTime.UtcNow);
            await tec.SaveChangesAsync();
        }

        (await PendientesAsync()).Should().Be(0);
        (await contador.ContarAsync(delOtroTce, CancellationToken.None)).Should().Be(0);
        (await contador.ContarAsync(visibles, CancellationToken.None)).Should().Be(0);
    }

    [Fact]
    public async Task El_total_sin_datos_individuales_baja_con_cada_decision_y_retirada_hasta_cero()
    {
        (await PendientesAsync()).Should().Be(3);
        (await DecidirAsync(_ana, confirmar: true)).Should().Be("Confirmada");
        (await PendientesAsync()).Should().Be(2);
        (await DecidirAsync(_luis, confirmar: false)).Should().Be("Rechazada");
        (await PendientesAsync()).Should().Be(1);

        await using (var contexto = Contexto(_tec.Id, _adminTec))
        {
            (await contexto.AsignacionesTrabajadorContratoAcceso.SingleAsync(a => a.Id == _eva)).Retirar(_adminTec, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        (await PendientesAsync()).Should().Be(0);
        (await TrazasAsync()).Should().BeEmpty("el contador no entrega datos individuales");
    }

    [Fact]
    public async Task El_recuento_por_contrato_da_a_cada_Gestora_CAE_solo_los_contratos_de_su_cartera()
    {
        // En el papel TenantDeOrigen, la Asignación de Operación Outbound acota cada cartera.
        // El papel Inbound tiene otro criterio y no usa la Asignación de Cartera como límite.
        Guid otroContrato;
        await using (var contexto = Contexto(_tce.Id))
        {
            var primero = await contexto.ContratosAcceso.SingleAsync(c => c.Id == _contrato);
            var otraPropia = new Empresa("Montajes del Norte", "B10380202");
            contexto.Empresas.Add(otraPropia);
            var centro = new Centro(otraPropia.Id, otraPropia.Id, "Segundo Centro de trabajo");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();
            var contrato = ContratoAcceso.Crear(
                otraPropia.Id, centro.Id, primero.EmpresaContratistaId, _hoy.AddDays(-10), null, null);
            contrato.VincularTenantContratista(_tec.Id);
            contexto.ContratosAcceso.Add(contrato);

            var ahora = DateTime.UtcNow;
            foreach (var (gestora, clienteEmpresarialId) in new[]
                     {
                         (_gestorTce, primero.ClienteEmpresarialId), (_otroGestorTce, otraPropia.Id),
                     })
            {
                var operacion = AsignacionOperacion.Interna(_tce.Id, ServicioCae.Outbound,
                    AmbitoAsignacion.DeRelacionCliente(clienteEmpresarialId), ahora, null, ahora);
                contexto.AsignacionesOperacion.Add(operacion);
                contexto.AsignacionesCartera.Add(
                    AsignacionCartera.Interna(operacion, gestora, AmbitoAsignacion.Universal, ahora, null, ahora));
            }

            await contexto.SaveChangesAsync();
            otroContrato = contrato.Id;
        }

        await using (var contexto = Contexto(_tec.Id, _adminTec))
        {
            contexto.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                _tce.Id, otroContrato, await CentroDelContratoAsync(otroContrato), _trabajadorAna, _adminTec, DateTime.UtcNow));
            await contexto.SaveChangesAsync();
        }

        (await PorContratoAsync(_gestorTce, otroContrato)).Should().BeEquivalentTo(new Dictionary<Guid, int?> { [_contrato] = 3 });
        (await PorContratoAsync(_otroGestorTce, otroContrato)).Should().BeEquivalentTo(new Dictionary<Guid, int?> { [otroContrato] = 1 });

        (await DecidirAsync(_ana, confirmar: true)).Should().Be("Confirmada");

        (await PorContratoAsync(_gestorTce, otroContrato)).Should().BeEquivalentTo(new Dictionary<Guid, int?> { [_contrato] = 2 });
        (await PorContratoAsync(_otroGestorTce, otroContrato)).Should().BeEquivalentTo(new Dictionary<Guid, int?> { [otroContrato] = 1 });
        (await TrazasAsync()).Should().BeEmpty("el recuento por contrato no entrega datos individuales");
    }

    // El handler real, con el alcance real de una Gestora CAE del Tenant TCE, bajo cae_app_runtime.
    private async Task<IReadOnlyDictionary<Guid, int?>> PorContratoAsync(Guid gestora, Guid otroContrato)
    {
        var usuario = new CurrentUserServiceFalso(
            gestora, Roles.GestorCae, tenantOrigenId: _tce.Id, papel: PapelActivo.TenantDeOrigen);
        var tenant = new TenantActualAmbiental { TenantId = _tce.Id };
        var sesion = new SesionPrivilegiadaAusente();
        await using var contexto = Contexto(_tce.Id, gestora);
        var handler = new ObtenerContratosAccesoQueryHandler(contexto,
            new AlcanceDatosService(contexto, usuario, tenant, sesion), new PoliticaNotaInterna(usuario, sesion, tenant),
            new AutorizacionInbound(usuario), RecuentoAsignacionesPruebas.Para(_tce.Id, gestora));
        var pagina = await handler.Handle(new() { IdsPagina = [_contrato, otroContrato, _deOtroTce] }, CancellationToken.None);
        return pagina.ToDictionary(c => c.Id, c => c.AsignacionesPorDecidir);
    }

    [Theory]
    [InlineData("Línea finalizada")]
    [InlineData("Contrato finalizado")]
    [InlineData("Participación retirada")]
    public async Task El_recuento_exige_vigencia_para_leer_y_decidir(string cambio)
    {
        (await PendientesAsync()).Should().Be(3);
        await using (var contexto = Contexto(_tce.Id))
        {
            var contrato = await contexto.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contrato);
            switch (cambio)
            {
                case "Línea finalizada":
                    var linea = await contexto.ProductosContratados.SingleAsync(p => p.Linea == LineaProductoContratado.Inbound);
                    linea.Finalizar(DateTime.UtcNow.AddSeconds(-1), DateTime.UtcNow);
                    break;
                case "Contrato finalizado":
                    contrato.Finalizar(_hoy.AddDays(2), _hoy);
                    break;
                case "Participación retirada":
                    var otra = Empresa.CrearComoContraparte("Otra Empresa contratista", "B10380202");
                    contexto.Empresas.Add(otra);
                    await contexto.SaveChangesAsync();
                    contrato.AnadirParticipacion(otra.Id, _hoy);
                    await contexto.SaveChangesAsync();
                    contrato.RetirarParticipacion(contrato.EmpresaContratistaId, _hoy, _gestorTce, DateTime.UtcNow);
                    break;
            }
            await contexto.SaveChangesAsync();
        }

        (await PendientesAsync()).Should().Be(0);
    }

    [Fact]
    public async Task El_contexto_firmado_excluye_el_contrato_ajeno_y_no_duplica_el_propio()
    {
        await using var contexto = Contexto(_otroTce.Id, _adminOtroTce);
        var total = await contexto.Database.SqlQuery<int>(
            $"SELECT public.app_inbound_tce_asignaciones_pendientes(ARRAY[{_contrato}, {_deOtroTce}, {_deOtroTce}]) AS \"Value\"")
            .SingleAsync();

        total.Should().Be(1);
    }

    [Fact]
    public async Task Solo_las_pendientes_y_confirmadas_permiten_cotejar_la_identidad()
    {
        (await DecidirAsync(_ana, confirmar: true)).Should().Be("Confirmada");
        (await DecidirAsync(_luis, confirmar: false)).Should().Be("Rechazada");

        var leidas = await LeerAsync(_tce.Id, _gestorTce, _contrato);

        leidas.Select(a => (a.AsignacionId, a.TrabajadorId, a.Nombre, a.Apellidos, a.Dni, a.Estado)).Should().BeEquivalentTo(
        [
            (_ana, _trabajadorAna, "Ana", "Pérez", (string?)"12345678Z", "Confirmada"),
            (_luis, _trabajadorLuis, "Luis", "García", (string?)null, "Rechazada"),
            (_eva, _trabajadorEva, "Eva", "Ruiz", (string?)"00000001R", "PendienteDeConfirmar"),
        ], "el historial de rechazo conserva el nombre sin devolver el documento");
        leidas.Single(a => a.AsignacionId == _eva).EmpresaEmpleadora.Should().Be("Empresa contratista");
        leidas.Single(a => a.AsignacionId == _luis).EmpresaEmpleadora.Should().BeNull();
        var centro = await CentroDelContratoAsync(_contrato);
        leidas.Should().OnlyContain(a => a.CentroId == centro);
        leidas.Single(a => a.AsignacionId == _eva).DecididaEnUtc.Should().BeNull();
        leidas.Single(a => a.AsignacionId == _ana).DecididaEnUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task Retirar_corta_el_cotejo_de_ese_contrato_y_conserva_el_del_otro()
    {
        (await LeerAsync(_tce.Id, _gestorTce, _contrato)).Single(a => a.AsignacionId == _ana).Dni.Should().Be("12345678Z");
        await using (var contexto = Contexto(_tec.Id, _adminTec))
        {
            (await contexto.AsignacionesTrabajadorContratoAcceso.SingleAsync(a => a.Id == _ana)).Retirar(_adminTec, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        (await LeerAsync(_tce.Id, _gestorTce, _contrato)).Should().NotContain(a => a.TrabajadorId == _trabajadorAna);
        (await LeerAsync(_otroTce.Id, _adminOtroTce, _deOtroTce)).Single().Dni.Should().Be("12345678Z");
    }

    [Fact]
    public async Task Rechazar_tras_confirmar_quita_el_DNI()
    {
        (await DecidirAsync(_ana, confirmar: true)).Should().Be("Confirmada");
        (await LeerAsync(_tce.Id, _gestorTce, _contrato)).Single(a => a.AsignacionId == _ana).Dni.Should().Be("12345678Z");

        (await DecidirAsync(_ana, confirmar: false)).Should().Be("RechazadaTrasConfirmar");
        var ana = (await LeerAsync(_tce.Id, _gestorTce, _contrato)).Single(a => a.AsignacionId == _ana);
        ana.Estado.Should().Be("Rechazada");
        ana.Dni.Should().BeNull("el rechazo corta la lectura del DNI, como corta la C4");
    }

    [Fact]
    public async Task El_otro_Tenant_TCE_no_ve_nada_del_contrato_ajeno_y_si_la_suya_por_su_contrato()
    {
        (await DecidirAsync(_ana, confirmar: true)).Should().Be("Confirmada");

        (await LeerAsync(_otroTce.Id, _adminOtroTce, _contrato)).Should().BeEmpty("el contrato no es del Tenant del contexto");
        (await LeerAsync(_otroTce.Id, _adminOtroTce, _deOtroTce)).Select(a => (a.AsignacionId, a.Estado, a.Dni)).Should().Equal(
            [(_anaEnOtroTce, "PendienteDeConfirmar", (string?)"12345678Z")],
            "control positivo: OTRO_TCE ve la asignación de su propio contrato con el DNI para cotejar");
    }

    [Fact]
    public async Task Un_contrato_ajeno_o_inexistente_no_devuelve_nada()
    {
        (await LeerAsync(_tce.Id, _gestorTce, _deOtroTce)).Should().BeEmpty("el contrato es de OTRO_TCE");
        (await LeerAsync(_tce.Id, _gestorTce, Guid.NewGuid())).Should().BeEmpty();
        (await LeerAsync(_tec.Id, _adminTec, _contrato)).Should().BeEmpty("el Tenant TEC no lee por aquí sus propias asignaciones");
        (await LeerAsync(_tce.Id, _gestorTce, _contrato)).Should().HaveCount(3, "control positivo");
    }

    [Fact]
    public async Task Sin_el_gate_C1_a_C3_no_devuelve_nada()
    {
        (await LeerAsync(_tce.Id, _gestorTce, _contrato)).Should().HaveCount(3, "control positivo");

        await using (var contexto = Contexto(_tec.Id, _adminTec))
        {
            contexto.RevocacionesLecturaTenantTce.Add(RevocacionLecturaTenantTce.Revocar(_tce.Id, _adminTec, DateTime.UtcNow));
            await contexto.SaveChangesAsync();
        }

        (await PendientesAsync()).Should().Be(0);
        (await LeerAsync(_tce.Id, _gestorTce, _contrato)).Should().BeEmpty("C2: el Tenant TEC revocó la lectura de este Tenant TCE");
        (await LeerAsync(_otroTce.Id, _adminOtroTce, _deOtroTce)).Should().HaveCount(1, "la revocación es solo del par");

        await using (var contexto = Contexto(_tec.Id, _adminTec))
        {
            (await contexto.ConsentimientosLecturaDocumental.SingleAsync()).Revocar(_adminTec, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        (await LeerAsync(_otroTce.Id, _adminOtroTce, _deOtroTce)).Should().BeEmpty("C1: sin consentimiento, nada (B9-3)");
    }

    [Fact]
    public async Task La_Rechazada_retirada_sigue_y_la_retirada_por_confirmar_no()
    {
        (await DecidirAsync(_luis, confirmar: false)).Should().Be("Rechazada");
        Guid luisOtraVez;
        await using (var contexto = Contexto(_tec.Id, _adminTec))
        {
            (await contexto.AsignacionesTrabajadorContratoAcceso.SingleAsync(a => a.Id == _eva)).Retirar(_adminTec, DateTime.UtcNow);
            (await contexto.AsignacionesTrabajadorContratoAcceso.SingleAsync(a => a.Id == _luis)).Retirar(_adminTec, DateTime.UtcNow);
            var otraVez = AsignacionTrabajadorContratoAcceso.Asignar(
                _tce.Id, _contrato, await CentroDelContratoAsync(_contrato), _trabajadorLuis, _adminTec, DateTime.UtcNow);
            contexto.AsignacionesTrabajadorContratoAcceso.Add(otraVez);
            await contexto.SaveChangesAsync();
            luisOtraVez = otraVez.Id;
        }

        (await LeerAsync(_tce.Id, _gestorTce, _contrato)).Select(a => (a.AsignacionId, a.Estado)).Should().BeEquivalentTo(
        [
            (_ana, "PendienteDeConfirmar"),
            (_luis, "Rechazada"),
            (luisOtraVez, "PendienteDeConfirmar"),
        ], "D2: el Gestor CAE conserva lo que rechazó aunque el Tenant TEC lo retire y vuelva a asignar; Eva, retirada sin decidir, no sale");
    }

    [Fact]
    public async Task Ni_la_retirada_ni_el_Trabajador_anonimizado_o_eliminado_salen()
    {
        await using (var contexto = Contexto(_tec.Id, _adminTec))
        {
            (await contexto.AsignacionesTrabajadorContratoAcceso.SingleAsync(a => a.Id == _eva)).Retirar(_adminTec, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        (await LeerAsync(_tce.Id, _gestorTce, _contrato)).Select(a => a.AsignacionId).Should().BeEquivalentTo([_ana, _luis]);

        await using (var contexto = Contexto(_tec.Id))
        {
            (await contexto.Trabajadores.SingleAsync(t => t.Id == _trabajadorLuis)).Anonimizar(DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        (await PendientesAsync()).Should().Be(1);
        (await LeerAsync(_tce.Id, _gestorTce, _contrato)).Select(a => a.AsignacionId).Should().Equal(_ana);

        await using (var contexto = Contexto(_tec.Id))
        {
            (await contexto.Trabajadores.SingleAsync(t => t.Id == _trabajadorAna)).MarcarComoEliminado(_adminTec);
            await contexto.SaveChangesAsync();
        }

        (await PendientesAsync()).Should().Be(0);
        (await LeerAsync(_tce.Id, _gestorTce, _contrato)).Should().BeEmpty();
    }

    [Fact]
    public async Task Cada_lectura_deja_traza_que_ve_el_Tenant_TEC_y_no_el_Tenant_TCE()
    {
        (await LeerAsync(_tce.Id, _gestorTce, _contrato)).Should().HaveCount(3);

        Guid consentimiento;
        await using (var tec = Contexto(_tec.Id, _adminTec))
        {
            consentimiento = (await tec.ConsentimientosLecturaDocumental.SingleAsync()).Id;
            var traza = (await tec.AccesosLecturaInbound.ToListAsync()).Should().ContainSingle(
                "DN-c: una fila por lectura, que el Tenant TEC, propietario del dato, lee bajo el runtime").Subject;
            (traza.TenantId, traza.Tipo, traza.ConsentimientoId, traza.AutorizacionId, traza.ContratoAccesoId, traza.TenantLectorId,
                    traza.TenantOrigenLectorId, traza.UsuarioId, traza.DocumentoId)
                .Should().Be((_tec.Id, TipoAccesoLecturaInbound.Asignaciones, (Guid?)consentimiento, (Guid?)null, _contrato, _tce.Id,
                    (Guid?)null, _gestorTce, (Guid?)null));
        }

        await using (var tce = Contexto(_tce.Id, _gestorTce))
            (await tce.AccesosLecturaInbound.IgnoreQueryFilters().CountAsync())
                .Should().Be(0, "la traza vive en el Tenant TEC: la RLS se la oculta al Tenant TCE que leyó");

        (await LeerAsync(_tce.Id, _gestorTce, _contrato)).Should().HaveCount(3);
        (await LeerAsync(_otroTce.Id, _adminOtroTce, _deOtroTce)).Should().HaveCount(1);
        (await TrazasAsync()).Select(a => (a.TenantLectorId, a.ContratoAccesoId)).Should().BeEquivalentTo(
            [(_tce.Id, _contrato), (_tce.Id, _contrato), (_otroTce.Id, _deOtroTce)], "cada lectura deja la suya, con su Tenant lector");
    }

    [Fact]
    public async Task Una_lectura_que_el_gate_niega_no_deja_traza()
    {
        (await LeerAsync(_tce.Id, _gestorTce, _deOtroTce)).Should().BeEmpty();
        (await LeerAsync(_tce.Id, _gestorTce, Guid.NewGuid())).Should().BeEmpty();
        (await LeerAsync(_tec.Id, _adminTec, _contrato)).Should().BeEmpty();
        (await TrazasAsync()).Should().BeEmpty("ninguna de esas llamadas dio lectura");

        await using (var contexto = Contexto(_tec.Id, _adminTec))
        {
            contexto.RevocacionesLecturaTenantTce.Add(RevocacionLecturaTenantTce.Revocar(_tce.Id, _adminTec, DateTime.UtcNow));
            await contexto.SaveChangesAsync();
        }

        (await LeerAsync(_tce.Id, _gestorTce, _contrato)).Should().BeEmpty();
        (await TrazasAsync()).Should().BeEmpty("C2: sin el gate no hay lectura ni traza");
    }

    [Fact]
    public async Task Dentro_de_una_transaccion_el_lector_se_niega_antes_de_llamar_a_la_base()
    {
        await using (var contexto = Contexto(_tce.Id, _gestorTce))
        {
            var lector = new LectorAsignacionesContratoTceEnBase(contexto);
            await using (var transaccion = await contexto.Database.BeginTransactionAsync())
            {
                await FluentActions.Awaiting(() => lector.AsignacionesDelContratoAsync(_contrato))
                    .Should().ThrowAsync<InvalidOperationException>().WithMessage("*transacción*");
                await transaccion.RollbackAsync();
            }

            using (new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
            {
                await FluentActions.Awaiting(() => lector.AsignacionesDelContratoAsync(_contrato))
                    .Should().ThrowAsync<InvalidOperationException>("también una transacción ambiental, en la que Npgsql se alista");
            }

            (await TrazasAsync()).Should().BeEmpty("las rechazadas no llegaron a la base");
            (await lector.AsignacionesDelContratoAsync(_contrato)).Should().HaveCount(3, "control: fuera de la transacción se lee");
        }

        (await TrazasAsync()).Should().ContainSingle("solo la lectura de fuera de la transacción");
    }

    [Theory]
    [InlineData(System.Data.IsolationLevel.RepeatableRead)]
    [InlineData(System.Data.IsolationLevel.Serializable)]
    public async Task Fuera_de_READ_COMMITTED_la_funcion_responde_25000(System.Data.IsolationLevel aislamiento)
    {
        var anterior = () => FuncionesInboundSinConsumidorDePrueba.LeerAsignacionesV1ComoPropietarioAsync(
            _cadena, _tce.Id, _gestorTce, _contrato, aislamiento);
        (await anterior.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("25000",
            "con la instantánea de la transacción no vería una revocación del par ya confirmada");

        await using (var contexto = Contexto(_tce.Id, _gestorTce))
        {
            await using var transaccion = await contexto.Database.BeginTransactionAsync(aislamiento);
            var contar = () => new ContadorAsignacionesPendientesTceEnBase().ContarAsync(
                contexto.ContratosAcceso.Select(c => c.Id), CancellationToken.None);
            (await contar.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("25000");
        }

        // La v2 también: pg_xact_status no depende de la instantánea y un testigo confirmado antes pasaría, así que sin la
        // guarda el gate vería una instantánea anterior a una revocación ya confirmada.
        var testigo = (await ReservarAsync(_tce.Id, _gestorTce, _contrato))!.Value;
        await using (var contexto = Contexto(_tce.Id, _gestorTce))
        {
            await using var transaccion = await contexto.Database.BeginTransactionAsync(aislamiento);
            var llamada = () => LeerConTestigoAsync(contexto, _contrato, testigo);
            (await llamada.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("25000");
        }

        (await EstadoDeLaReservaAsync(testigo)).Should().Be(("committed", false));
        (await LeerConTestigoAsync(_tce.Id, _gestorTce, _contrato, testigo)).Should().HaveCount(3, "control: en READ COMMITTED la v2 da filas");
        (await LeerAsync(_tce.Id, _gestorTce, _contrato)).Should().HaveCount(3, "control: en READ COMMITTED la misma lectura da filas");
    }

    [Fact]
    public async Task Sin_C3_solo_no_devuelve_nada()
    {
        (await LeerAsync(_tce.Id, _gestorTce, _contrato)).Should().HaveCount(3, "control positivo");

        var trazasPrevias = (await TrazasAsync()).Count;

        // Solo C3: el Tenant TEC cambia su decisión sobre este Tenant TCE a un rechazo (primero cierra la vigente, una por
        // par en todo instante, y luego da de alta la contraria), como en LecturaInboundBajoRuntimeTests.
        await using (var contexto = Contexto(_tec.Id, _adminTec))
        {
            var vigente = await contexto.ConfirmacionesTenantTce.SingleAsync(c => c.TenantTceId == _tce.Id && c.SustituidaEnUtc == null);
            var rechazo = vigente.CambiarDecision(_adminTec, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
            contexto.ConfirmacionesTenantTce.Add(rechazo);
            await contexto.SaveChangesAsync();
        }

        // C1 y C2 siguen intactos: el consentimiento sin revocar y ninguna revocación del par.
        await using (var contexto = Contexto(_tec.Id, _adminTec))
        {
            (await contexto.ConsentimientosLecturaDocumental.CountAsync(c => c.RevocadoEnUtc == null)).Should().Be(1, "C1 sigue vigente");
            (await contexto.RevocacionesLecturaTenantTce.CountAsync()).Should().Be(0, "C2: el par no tiene revocación");
        }

        (await PendientesAsync()).Should().Be(0);
        (await LeerAsync(_tce.Id, _gestorTce, _contrato)).Should().BeEmpty("C3: sin confirmación vigente del Tenant TCE, nada");
        (await TrazasAsync()).Should().HaveCount(trazasPrevias, "una lectura que C3 niega no deja traza");
        (await LeerAsync(_otroTce.Id, _adminOtroTce, _deOtroTce)).Should().HaveCount(1, "la confirmación de OTRO_TCE sigue vigente");
    }

    [Fact]
    public async Task Una_asignacion_del_mismo_contrato_a_otro_Centro_o_a_otro_Tenant_TCE_no_sale()
    {
        Guid aOtroCentro, aOtroTce;
        await using (var contexto = Contexto(_tec.Id))
        {
            var empresa = (await contexto.Trabajadores.SingleAsync(t => t.Id == _trabajadorAna)).EmpresaId!.Value;
            var iker = Trabajador.DeEmpresa(empresa, "Iker", "Sanz", "00000002W");
            var nora = Trabajador.DeEmpresa(empresa, "Nora", "Gil", "00000003A");
            contexto.Trabajadores.AddRange(iker, nora);
            await contexto.SaveChangesAsync();

            // Cada una cambia una sola coordenada respecto de las de la siembra: el Centro, o el Tenant TCE.
            var otroCentro = AsignacionTrabajadorContratoAcceso.Asignar(_tce.Id, _contrato, Guid.NewGuid(), iker.Id, _adminTec, DateTime.UtcNow);
            var otroTce = AsignacionTrabajadorContratoAcceso.Asignar(
                _otroTce.Id, _contrato, await CentroDelContratoAsync(_contrato), nora.Id, _adminTec, DateTime.UtcNow);
            contexto.AsignacionesTrabajadorContratoAcceso.AddRange(otroCentro, otroTce);
            await contexto.SaveChangesAsync();
            (aOtroCentro, aOtroTce) = (otroCentro.Id, otroTce.Id);
        }

        (await PendientesAsync()).Should().Be(3);
        var leidas = (await LeerAsync(_tce.Id, _gestorTce, _contrato)).Select(a => a.AsignacionId).ToList();
        leidas.Should().BeEquivalentTo([_ana, _luis, _eva], "control positivo: las de la siembra siguen saliendo");
        leidas.Should().NotContain(aOtroCentro, "la asignación no es del Centro que el contrato tiene hoy");
        leidas.Should().NotContain(aOtroTce, "la asignación nombra a otro Tenant TCE aunque el contrato sea este");
    }

    [Fact]
    public async Task Una_lectura_concedida_con_la_lista_vacia_tambien_deja_traza()
    {
        await using (var contexto = Contexto(_tec.Id, _adminTec))
        {
            foreach (var asignacion in await contexto.AsignacionesTrabajadorContratoAcceso.Where(a => a.ContratoAccesoId == _contrato).ToListAsync())
                asignacion.Retirar(_adminTec, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        (await LeerAsync(_tce.Id, _gestorTce, _contrato)).Should().BeEmpty("las tres se retiraron sin decidir");
        (await TrazasAsync()).Should().ContainSingle("el gate dio la lectura: la traza no depende de que haya filas")
            .Which.TenantLectorId.Should().Be(_tce.Id);
    }

    [Fact]
    public async Task Con_el_token_de_otro_Tenant_TCE_no_hay_lectura_ni_traza_aunque_la_GUC_diga_el_Tenant_TCE()
    {
        await using var contexto = Contexto(_otroTce.Id, _adminOtroTce);
        var lector = new LectorAsignacionesContratoTceEnBase(contexto);

        await contexto.Database.OpenConnectionAsync();
        await contexto.Database.ExecuteSqlAsync($"SELECT set_config('app.tenant_id', {_tce.Id.ToString()}, false)");
        (await contexto.Database.SqlQueryRaw<string>("SELECT current_setting('app.tenant_id') AS \"Value\"").SingleAsync())
            .Should().Be(_tce.Id.ToString(), "control: la GUC quedó con el Tenant TCE del contrato");

        (await lector.AsignacionesDelContratoAsync(_contrato)).Should().BeEmpty("el Tenant TCE sale del token firmado, no de la GUC");
        (await TrazasAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task El_Down_con_trazas_Asignaciones_falla_y_no_deja_nada_a_medias()
    {
        (await LeerAsync(_tce.Id, _gestorTce, _contrato)).Should().HaveCount(3);
        (await TrazasAsync()).Should().ContainSingle();

        // Sin IMigrator: el SQL que EF genera para el Down, en una transacción, como la de la migración.
        await using (var contexto = Contexto(_tec.Id))
        {
            var comandos = contexto.GetService<IMigrationsSqlGenerator>()
                .Generate(new AnadeAsignacionesDelContratoParaTce().DownOperations, contexto.Model);
            comandos.Should().HaveCountGreaterThanOrEqualTo(3, "control: borra la función, quita el CHECK y lo vuelve a poner");
            comandos.Should().OnlyContain(c => !c.TransactionSuppressed,
                "el migrador ejecuta el Down en una sola transacción solo si ningún comando la suprime; si no, el borrado de la función sobreviviría al fallo del CHECK");
            await contexto.Database.OpenConnectionAsync();
            await using var transaccion = await contexto.Database.BeginTransactionAsync();
            var down = async () =>
            {
                foreach (var comando in comandos)
                    await contexto.Database.ExecuteSqlRawAsync(comando.CommandText);
            };
            (await down.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation,
                "el CHECK anterior no admite una traza Asignaciones");
            await transaccion.RollbackAsync();
        }

        (await TrazasAsync()).Should().ContainSingle("el rollback conserva la traza");
        (await FuncionesInboundSinConsumidorDePrueba.LeerAsignacionesV1ComoPropietarioAsync(
            _cadena, _tce.Id, _gestorTce, _contrato)).Should().Be(3, "el rollback conserva también la función v1");
    }

    [Fact]
    public async Task El_runtime_con_contexto_firmado_no_ejecuta_la_v1_y_la_traza_de_la_v2_sobrevive_al_rollback()
    {
        await using var contexto = Contexto(_tce.Id, _gestorTce);
        var anterior = () => contexto.Database.SqlQueryRaw<Guid>(
            "SELECT \"AsignacionId\" AS \"Value\" FROM public.app_inbound_tce_asignaciones_del_contrato({0})", _contrato).ToListAsync();
        var fallo = (await anterior.Should().ThrowAsync<PostgresException>()).Which;
        fallo.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        fallo.Where.Should().BeNullOrEmpty("se deniega EXECUTE antes de entrar en la función");
        (await TrazasAsync()).Should().BeEmpty();

        var testigo = (await ReservarAsync(_tce.Id, _gestorTce, _contrato))!.Value;
        await using var transaccion = await contexto.Database.BeginTransactionAsync();
        (await LeerConTestigoAsync(contexto, _contrato, testigo)).Should().HaveCount(3);
        await transaccion.RollbackAsync();

        (await EstadoDeLaReservaAsync(testigo)).Should().Be(("committed", false),
            "se revierte el consumo, pero la reserva ya estaba confirmada antes de entregar las filas");
    }

    [Fact]
    public async Task El_Down_restaura_los_dos_cuerpos_SQL_y_el_permiso_de_la_v1()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        var migracion = new AcotaLecturasYReferenciaInbound();

        async Task<string> EscalarAsync(string sql)
        {
            await using var comando = new NpgsqlCommand(sql, conexion, transaccion);
            return (string)(await comando.ExecuteScalarAsync())!;
        }

        const string permiso = "SELECT has_function_privilege('cae_app_runtime', 'public.app_inbound_tce_asignaciones_del_contrato(uuid)', 'EXECUTE')::text";
        const string ingresos = "SELECT prosrc FROM pg_proc WHERE oid = 'public.app_inbound_tec_ingresos(date,date)'::regprocedure";
        const string referencia = "SELECT prosrc FROM pg_proc WHERE oid = 'public.app_inbound_tenant_tec_elegible_para_contrato(uuid)'::regprocedure";
        var ingresosActuales = await EscalarAsync(ingresos);
        var referenciaActual = await EscalarAsync(referencia);
        (await EscalarAsync(permiso)).Should().Be("false");

        foreach (var operacion in migracion.DownOperations.Cast<SqlOperation>())
        {
            await using var comando = new NpgsqlCommand(operacion.Sql, conexion, transaccion);
            await comando.ExecuteNonQueryAsync();
        }
        (await EscalarAsync(permiso)).Should().Be("true");
        (await EscalarAsync(ingresos)).Should().Be(EndureceFuncionesDefinerInbound.IngresosEndurecida.Split("$$")[1]);
        (await EscalarAsync(referencia)).Should().Be(
            AnadeVinculoContratoPorCifInbound.CreaPredicadoTenantTecElegibleParaContrato.ReplaceLineEndings("\n").Split("$$")[1]);

        foreach (var operacion in migracion.UpOperations.Cast<SqlOperation>())
        {
            await using var comando = new NpgsqlCommand(operacion.Sql, conexion, transaccion);
            await comando.ExecuteNonQueryAsync();
        }
        (await EscalarAsync(permiso)).Should().Be("false");
        // RectificaEntradaInbound cambia después tres condiciones de esta lectura; el resto debe ser idéntico.
        string SinRectificada(string alias) =>
            $""" AND NOT EXISTS (SELECT FROM public."RegistrosAcceso" cr WHERE cr."TenantId" = {alias}."TenantId" AND cr."EntradaRectificadaId" = {alias}."Id")""";
        var anteriorARectificar = ingresosActuales;
        foreach (var (actual, antes) in new[]
                 {
                     ("""sa."Tipo" = 'Salida'""", """sa."Tipo" <> 'Entrada'"""),
                     (SinRectificada("e"), ""),
                     (SinRectificada("x"), ""),
                 })
        {
            anteriorARectificar.Split(actual).Should().HaveCount(2);
            anteriorARectificar = anteriorARectificar.Replace(actual, antes, StringComparison.Ordinal);
        }
        (await EscalarAsync(ingresos)).Should().Be(anteriorARectificar);
        (await EscalarAsync(referencia)).Should().Be(referenciaActual);
        await transaccion.RollbackAsync();
    }

    [Fact]
    public async Task Sin_contexto_firmado_la_funcion_se_niega()
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        // La identidad propietaria entra en la v1 para comprobar la guarda del contexto tras retirar EXECUTE al runtime.
        await using var propietaria = new NpgsqlConnection(_cadena);
        await propietaria.OpenAsync();
        await using var leer = new NpgsqlCommand("SELECT * FROM public.app_inbound_tce_asignaciones_del_contrato(@contrato)", propietaria);
        leer.Parameters.AddWithValue("contrato", _contrato);

        var excepcion = await Assert.ThrowsAsync<PostgresException>(() => leer.ExecuteNonQueryAsync());

        excepcion.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        excepcion.MessageText.Should().Contain("Sin contexto firmado");

        // La v2, con un testigo confirmado de verdad: sin contexto firmado, 42501 por la comprobación del contexto (el runtime
        // sí tiene EXECUTE), y el testigo sigue sin consumir.
        var testigo = (await ReservarAsync(_tce.Id, _gestorTce, _contrato))!.Value;
        await ComprobarDenegacionPorContextoAsync(conexion, testigo);
    }

    [Fact]
    public async Task Con_firma_del_Tenant_TCE_sin_usuario_la_v2_responde_42501_y_conserva_el_testigo()
    {
        var testigo = (await ReservarAsync(_tce.Id, _gestorTce, _contrato))!.Value;
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: _tce.Id, tenantOrigenId: _tce.Id);
        await using var control = new NpgsqlCommand("""
            SELECT public.app_ctx_valido() AND public.app_ctx_tenant_id() = @tce AND public.app_ctx_usuario_id() IS NULL
            """, conexion);
        control.Parameters.AddWithValue("tce", _tce.Id);
        (await control.ExecuteScalarAsync()).Should().Be(true, "la firma y el Tenant TCE son válidos y solo falta el usuario");

        await ComprobarDenegacionPorContextoAsync(conexion, testigo);

        (await LeerConTestigoAsync(_tce.Id, _gestorTce, _contrato, testigo)).Should().HaveCount(3);
        (await EstadoDeLaReservaAsync(testigo)).Should().Be(("committed", true));
    }

    private async Task ComprobarDenegacionPorContextoAsync(NpgsqlConnection conexion, Guid testigo)
    {
        await using var leerV2 = new NpgsqlCommand("SELECT * FROM public.app_inbound_tce_asignaciones_del_contrato_v2(@contrato, @testigo)", conexion);
        leerV2.Parameters.AddWithValue("contrato", _contrato);
        leerV2.Parameters.AddWithValue("testigo", testigo);
        var deLaV2 = await Assert.ThrowsAsync<PostgresException>(() => leerV2.ExecuteNonQueryAsync());
        deLaV2.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        deLaV2.MessageText.Should().Contain("Sin contexto firmado");

        await using var contar = new NpgsqlCommand("SELECT public.app_inbound_tce_asignaciones_pendientes(ARRAY[@contrato])", conexion);
        contar.Parameters.AddWithValue("contrato", _contrato);
        var delRecuento = await Assert.ThrowsAsync<PostgresException>(() => contar.ExecuteScalarAsync());
        delRecuento.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        delRecuento.MessageText.Should().Contain("Sin contexto firmado");
        (await EstadoDeLaReservaAsync(testigo)).Should().Be(("committed", false));
    }

    // Traza confirmada antes de entregar datos, PR 2 (AnadeLecturaAsignacionesConTestigo): la v2 solo entrega filas contra un
    // testigo de app_inbound_reservar_lectura confirmado, sin consumir, con menos de 30 s y del mismo actor, contrato y tipo.

    [Fact]
    public async Task Por_el_lector_dos_llamadas_en_autocommit_dan_las_filas_y_dejan_una_traza_confirmada_y_consumida()
    {
        (await LeerAsync(_tce.Id, _gestorTce, _contrato)).Select(a => a.AsignacionId).Should().BeEquivalentTo([_ana, _luis, _eva]);

        var traza = (await TrazasAsync()).Should().ContainSingle("la traza es la de la reserva: la v2 no inserta otra").Subject;
        (await EstadoDeLaReservaAsync(traza.Id)).Should().Be(("committed", true),
            "la reserva se confirmó en su propia transacción y la lectura la consumió");
    }

    [Fact]
    public async Task Reservar_y_leer_en_la_misma_transaccion_con_rollback_no_da_filas_ni_deja_traza()
    {
        await using (var contexto = Contexto(_tce.Id, _gestorTce))
        {
            await contexto.Database.OpenConnectionAsync();
            await using var transaccion = await contexto.Database.BeginTransactionAsync();
            var testigo = await ReservarAsync(contexto, _contrato);
            testigo.Should().NotBeNull("control: el gate está abierto");
            (await LeerConTestigoAsync(contexto, _contrato, testigo!.Value)).Should().BeEmpty("la xid de la reserva está en curso");
            await transaccion.RollbackAsync();
        }

        (await TrazasAsync()).Should().BeEmpty("el rollback se lleva la reserva, y no se entregó nada");
    }

    [Fact]
    public async Task Reservar_y_leer_en_la_misma_transaccion_no_da_filas_aunque_se_confirme()
    {
        Guid testigo;
        await using (var contexto = Contexto(_tce.Id, _gestorTce))
        {
            await contexto.Database.OpenConnectionAsync();
            await using (var transaccion = await contexto.Database.BeginTransactionAsync())
            {
                testigo = (await ReservarAsync(contexto, _contrato))!.Value;
                (await LeerConTestigoAsync(contexto, _contrato, testigo)).Should().BeEmpty("la xid de la reserva está en curso");
                await transaccion.CommitAsync();
            }

            // Una sola sentencia en autocommit: la reserva y la lectura van en la misma transacción implícita.
            (await contexto.Database.SqlQueryRaw<Guid>(
                """SELECT "AsignacionId" AS "Value" FROM public.app_inbound_tce_asignaciones_del_contrato_v2(@contrato, public.app_inbound_reservar_lectura('Asignaciones', @contrato, NULL))""",
                new NpgsqlParameter("contrato", _contrato)).ToListAsync()).Should().BeEmpty();
        }

        var trazas = await TrazasAsync();
        trazas.Should().HaveCount(2, "control: las dos reservas se confirmaron");
        foreach (var traza in trazas)
            (await EstadoDeLaReservaAsync(traza.Id)).Should().Be(("committed", false), "sin filas no hay consumo");
        (await LeerConTestigoAsync(_tce.Id, _gestorTce, _contrato, testigo)).Should().HaveCount(3,
            "control: ya confirmada, la misma reserva da filas en otra transacción");
    }

    [Fact]
    public async Task Un_testigo_de_otro_usuario_otro_Tenant_TCE_u_otro_Tenant_de_origen_no_da_filas_ni_se_consume()
    {
        var deTce = (await ReservarAsync(_tce.Id, _gestorTce, _contrato))!.Value;
        var deOtroTce = (await ReservarAsync(_otroTce.Id, _adminOtroTce, _deOtroTce))!.Value;

        (await LeerConTestigoAsync(_tce.Id, _otroGestorTce, _contrato, deTce)).Should().BeEmpty("es de otro usuario del mismo Tenant TCE");
        (await LeerConTestigoAsync(_tce.Id, _gestorTce, _contrato, deTce, tenantOrigen: Guid.NewGuid()))
            .Should().BeEmpty("el contexto lleva otro Tenant de origen");
        (await LeerConTestigoAsync(_tce.Id, _gestorTce, _contrato, deOtroTce)).Should().BeEmpty("es de otro Tenant TCE y otro contrato");
        (await LeerConTestigoAsync(_otroTce.Id, _adminOtroTce, _deOtroTce, deTce)).Should().BeEmpty("es de otro Tenant TCE y otro contrato");
        (await LeerConTestigoAsync(_tce.Id, _gestorTce, _contrato, Guid.NewGuid())).Should().BeEmpty("no existe");

        // Una traza v1, con las columnas de la reserva a NULL, no es un testigo.
        (await FuncionesInboundSinConsumidorDePrueba.LeerAsignacionesV1ComoPropietarioAsync(
            _cadena, _tce.Id, _gestorTce, _contrato)).Should().Be(3, "control: la v1 lee");
        var deV1 = (await TrazasAsync()).Single(t => t.Id != deTce && t.Id != deOtroTce).Id;
        (await LeerConTestigoAsync(_tce.Id, _gestorTce, _contrato, deV1)).Should().BeEmpty("una traza v1 no es una reserva");

        foreach (var testigo in new[] { deTce, deOtroTce })
            (await EstadoDeLaReservaAsync(testigo)).Should().Be(("committed", false), "un uso rechazado no consume el testigo");
        (await LeerConTestigoAsync(_tce.Id, _gestorTce, _contrato, deTce)).Should().HaveCount(3, "control: su dueño lee con él");
        (await LeerConTestigoAsync(_otroTce.Id, _adminOtroTce, _deOtroTce, deOtroTce)).Should().ContainSingle("y OTRO_TCE con el suyo");
    }

    // Cada caso cambia una sola coordenada de la traza, como propietario: el gate, el Tenant TEC y el consentimiento siguen
    // coincidiendo, así que solo la rechaza la comprobación de esa coordenada (un Tenant TCE con dos contratos con el mismo
    // Tenant TEC; un usuario de un Operador CAE externo que opera para dos Tenants beneficiarios; una reserva Perfiles, que
    // desde esta PR la reserva ya no admite hasta la PR 3).
    [Theory]
    [InlineData("ContratoAccesoId")]
    [InlineData("TenantLectorId")]
    [InlineData("Tipo")]
    public async Task Un_testigo_que_solo_difiere_en_el_contrato_el_Tenant_lector_o_el_tipo_no_da_filas_ni_se_consume(string columna)
    {
        var testigo = (await ReservarAsync(_tce.Id, _gestorTce, _contrato))!.Value;
        var sql = columna switch
        {
            "ContratoAccesoId" => """UPDATE public."AccesosLecturaInbound" SET "ContratoAccesoId" = gen_random_uuid() WHERE "Id" = @id""",
            "TenantLectorId" => """UPDATE public."AccesosLecturaInbound" SET "TenantLectorId" = gen_random_uuid() WHERE "Id" = @id""",
            _ => """UPDATE public."AccesosLecturaInbound" SET "Tipo" = 'Perfiles' WHERE "Id" = @id""",
        };
        await ComoPropietarioAsync(sql, testigo);

        (await LeerConTestigoAsync(_tce.Id, _gestorTce, _contrato, testigo)).Should().BeEmpty($"la traza dice otro {columna}");
        (await EstadoDeLaReservaAsync(testigo)).Should().Be(("committed", false));
        (await LeerAsync(_tce.Id, _gestorTce, _contrato)).Should().HaveCount(3, "control: con una reserva sin tocar, lee");
    }

    [Fact]
    public async Task Un_testigo_de_un_consentimiento_revocado_y_vuelto_a_otorgar_no_da_filas()
    {
        var testigo = (await ReservarAsync(_tce.Id, _gestorTce, _contrato))!.Value;
        await using (var contexto = Contexto(_tec.Id, _adminTec))
        {
            (await contexto.ConsentimientosLecturaDocumental.SingleAsync()).Revocar(_adminTec, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
            contexto.ConsentimientosLecturaDocumental.Add(ConsentimientoLecturaDocumental.Otorgar(_adminTec, "v1", DateTime.UtcNow));
            await contexto.SaveChangesAsync();
        }

        (await LeerConTestigoAsync(_tce.Id, _gestorTce, _contrato, testigo)).Should().BeEmpty(
            "la traza cita el consentimiento revocado, no el que ampara la lectura hoy");
        (await EstadoDeLaReservaAsync(testigo)).Should().Be(("committed", false));
        (await LeerAsync(_tce.Id, _gestorTce, _contrato)).Should().HaveCount(3, "control: con el consentimiento nuevo, una reserva nueva lee");
    }

    [Fact]
    public async Task Un_testigo_caducado_no_da_filas_y_la_antiguedad_se_mira_antes_que_su_transaccion()
    {
        var caducado = (await ReservarAsync(_tce.Id, _gestorTce, _contrato))!.Value;
        var reciente = (await ReservarAsync(_tce.Id, _gestorTce, _contrato))!.Value;
        await ComoPropietarioAsync("""UPDATE public."AccesosLecturaInbound" SET "MomentoUtc" = "MomentoUtc" - interval '31 seconds' WHERE "Id" = @id""", caducado);
        await ComoPropietarioAsync("""UPDATE public."AccesosLecturaInbound" SET "MomentoUtc" = "MomentoUtc" - interval '20 seconds' WHERE "Id" = @id""", reciente);

        (await LeerConTestigoAsync(_tce.Id, _gestorTce, _contrato, caducado)).Should().BeEmpty("tiene más de 30 s");
        (await EstadoDeLaReservaAsync(caducado)).Should().Be(("committed", false));
        (await LeerConTestigoAsync(_tce.Id, _gestorTce, _contrato, reciente)).Should().HaveCount(3, "control: con menos de 30 s lee");

        // Una xid del futuro, la de una traza de otro clúster restaurado, haría fallar pg_xact_status: si la traza ha
        // caducado, la v2 ni la mira.
        var restaurada = (await ReservarAsync(_tce.Id, _gestorTce, _contrato))!.Value;
        await ComoPropietarioAsync(
            """UPDATE public."AccesosLecturaInbound" SET "XidReserva" = (pg_current_xact_id()::text::numeric + 1000000)::text::xid8, "MomentoUtc" = "MomentoUtc" - interval '31 seconds' WHERE "Id" = @id""",
            restaurada);
        (await LeerConTestigoAsync(_tce.Id, _gestorTce, _contrato, restaurada)).Should().BeEmpty("caducada, sin llegar a pg_xact_status");

        await ComoPropietarioAsync("""UPDATE public."AccesosLecturaInbound" SET "MomentoUtc" = clock_timestamp() WHERE "Id" = @id""", restaurada);
        var sinCaducar = () => LeerConTestigoAsync(_tce.Id, _gestorTce, _contrato, restaurada);
        (await sinCaducar.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.InvalidParameterValue,
            "control del instrumento: sin caducar, la misma xid llega a pg_xact_status, que falla con una xid del futuro");
    }

    [Fact]
    public async Task Un_testigo_ya_consumido_no_da_filas_otra_vez()
    {
        var testigo = (await ReservarAsync(_tce.Id, _gestorTce, _contrato))!.Value;
        (await LeerConTestigoAsync(_tce.Id, _gestorTce, _contrato, testigo)).Should().HaveCount(3);
        (await EstadoDeLaReservaAsync(testigo)).Should().Be(("committed", true));

        (await LeerConTestigoAsync(_tce.Id, _gestorTce, _contrato, testigo)).Should().BeEmpty("el testigo es de un solo uso");
        (await TrazasAsync()).Should().ContainSingle();
    }

    // Revisión de Codex sobre c8fe04e38: esperar el bloqueo con la hora ya tomada dejaba pasar, tras el rollback de quien lo
    // tenía, un testigo caducado. Con SKIP LOCKED la segunda conexión ni espera ni devuelve filas.
    [Fact]
    public async Task Con_el_testigo_bloqueado_por_otra_conexion_la_lectura_no_espera_ni_da_filas()
    {
        var testigo = (await ReservarAsync(_tce.Id, _gestorTce, _contrato))!.Value;

        await using (var otra = new NpgsqlConnection(_cadena))
        {
            await otra.OpenAsync();
            await using var transaccion = await otra.BeginTransactionAsync();
            await using (var bloquear = new NpgsqlCommand(
                """SELECT 1 FROM public."AccesosLecturaInbound" WHERE "Id" = @id FOR UPDATE""", otra, transaccion))
            {
                bloquear.Parameters.AddWithValue("id", testigo);
                (await bloquear.ExecuteScalarAsync()).Should().Be(1, "control: la otra conexión retiene el bloqueo de la traza");
            }

            var reloj = System.Diagnostics.Stopwatch.StartNew();
            (await LeerConTestigoAsync(_tce.Id, _gestorTce, _contrato, testigo)).Should().BeEmpty("la traza está bloqueada");
            reloj.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "no espera al bloqueo (el comando esperaría hasta su timeout)");
            await transaccion.RollbackAsync();
        }

        (await EstadoDeLaReservaAsync(testigo)).Should().Be(("committed", false));
        (await LeerConTestigoAsync(_tce.Id, _gestorTce, _contrato, testigo)).Should().HaveCount(3,
            "control: sin el bloqueo, el mismo testigo lee");
    }

    // Solo la sentencia final toca Trabajadores. La espera en pg_locks demuestra que pasó las guardas con el testigo
    // vigente. Debe volver a mirar el reloj al desbloquearse, aunque solo hayan pasado unos milisegundos desde la caducidad.
    [Fact]
    public async Task Un_testigo_que_caduca_mientras_la_sentencia_final_espera_un_bloqueo_no_se_consume()
    {
        // Que no lea ni consuma se exige en cada intento. Solo es concluyente si observamos la espera antes de la
        // caducidad y la lectura termina antes de los 31 s, para descartar un segundo extra de vigencia.
        const int intentos = 4;
        var concluyente = false;
        for (var intento = 1; intento <= intentos && !concluyente; intento++)
        {
            var alLimite = (await ReservarAsync(_tce.Id, _gestorTce, _contrato))!.Value;
            var (filas, edadAlObservar, edadFinal) = await LeerConTrabajadoresBloqueadosAsync(alLimite, soltarCuandoCaduque: true);
            filas.Should().BeEmpty("al soltar el bloqueo el testigo ya tiene al menos 30 s");
            (await EstadoDeLaReservaAsync(alLimite)).Should().Be(("committed", false));
            concluyente = edadAlObservar < TimeSpan.FromSeconds(30) && edadFinal < TimeSpan.FromSeconds(31);
        }

        concluyente.Should().BeTrue(
            $"en al menos uno de los {intentos} intentos debe observarse la espera antes de los 30 s y terminar la lectura antes de los 31 s");

        var reciente = (await ReservarAsync(_tce.Id, _gestorTce, _contrato))!.Value;
        var control = await LeerConTrabajadoresBloqueadosAsync(reciente, soltarCuandoCaduque: false);
        control.EdadAlObservar.Should().BeLessThan(TimeSpan.FromSeconds(30), "el testigo de control debe seguir vigente al observar la espera");
        control.Filas.Should().HaveCount(3, "control: con la misma espera en la sentencia final, un testigo vigente lee");
        (await EstadoDeLaReservaAsync(reciente)).Should().Be(("committed", true));
    }

    private async Task<(List<Guid> Filas, TimeSpan EdadAlObservar, TimeSpan EdadFinal)> LeerConTrabajadoresBloqueadosAsync(
        Guid testigo, bool soltarCuandoCaduque)
    {
        await using var observadora = new NpgsqlConnection(_cadena);
        await observadora.OpenAsync();
        await using var otra = new NpgsqlConnection(_cadena);
        await otra.OpenAsync();
        await using var transaccion = await otra.BeginTransactionAsync();
        await using (var bloquear = new NpgsqlCommand("""LOCK TABLE public."Trabajadores" IN ACCESS EXCLUSIVE MODE""", otra, transaccion))
            await bloquear.ExecuteNonQueryAsync();

        await using var contexto = Contexto(_tce.Id, _gestorTce);
        await contexto.Database.OpenConnectionAsync();
        var pid = (await contexto.Database.SqlQueryRaw<int>("SELECT pg_backend_pid() AS \"Value\"").ToListAsync()).Single();
        if (soltarCuandoCaduque)
        {
            await using var envejecer = new NpgsqlCommand("""
                UPDATE public."AccesosLecturaInbound" SET "MomentoUtc" = clock_timestamp() - interval '25 seconds' WHERE "Id" = @id
                """, observadora);
            envejecer.Parameters.AddWithValue("id", testigo);
            (await envejecer.ExecuteNonQueryAsync()).Should().Be(1);
        }

        await using var edad = new NpgsqlCommand("""
            SELECT clock_timestamp() - "MomentoUtc" FROM public."AccesosLecturaInbound" WHERE "Id" = @id
            """, observadora);
        edad.Parameters.AddWithValue("id", testigo);
        List<Guid> filas;
        TimeSpan edadAlObservar;
        var lectura = LeerConTestigoAsync(contexto, _contrato, testigo);
        try
        {
            await EsperarAsync(observadora, lectura,
                $"""SELECT count(*) FROM pg_locks WHERE locktype = 'relation' AND relation = 'public."Trabajadores"'::regclass AND NOT granted AND pid = {pid}""",
                "la lectura no llegó a esperar a Trabajadores en la sentencia final");
            edadAlObservar = (TimeSpan)(await edad.ExecuteScalarAsync())!;
            if (soltarCuandoCaduque)
                await EsperarAsync(observadora, lectura,
                    $"""SELECT count(*) FROM public."AccesosLecturaInbound" WHERE "Id" = '{testigo}' AND "MomentoUtc" <= clock_timestamp() - interval '30 seconds'""",
                    "la traza no llegó a caducar");
        }
        finally
        {
            await transaccion.RollbackAsync();
            filas = await lectura;
        }

        return (filas, edadAlObservar, (TimeSpan)(await edad.ExecuteScalarAsync())!);
    }

    // Sondeo del catálogo o de la traza, no un tiempo fijo, como EsperarAQueEspereElCandadoAsync de LecturaInboundBajoRuntimeTests.
    private static async Task EsperarAsync(NpgsqlConnection observadora, Task lectura, string consulta, string motivo)
    {
        var limite = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            if (lectura.IsCompleted)
            {
                await lectura;
                throw new InvalidOperationException($"La lectura terminó antes de tiempo: {motivo}.");
            }
            await using (var comando = new NpgsqlCommand(consulta, observadora))
                if ((long)(await comando.ExecuteScalarAsync())! == 1)
                    return;
            DateTime.UtcNow.Should().BeBefore(limite, motivo);
            await Task.Delay(20);
        }
    }

    // Ronda 2 de Codex sobre 1dfdab06b: si la v2 bloqueara la traza antes de comprobar el actor, la llamada de otro actor con
    // ese Id la retendría hasta el fin de su transacción y su dueño, por SKIP LOCKED, leería vacío. Con los predicados del
    // actor en el SELECT que bloquea, la llamada ajena no bloquea ninguna fila y el dueño lee mientras sigue abierta.
    [Fact]
    public async Task La_llamada_de_otro_actor_con_el_testigo_no_lo_bloquea_y_su_dueno_lee_mientras_sigue_abierta()
    {
        var ajenos = new (Guid Tenant, Guid Usuario, Guid Contrato, Guid? Origen, string Quien)[]
        {
            (_tce.Id, _otroGestorTce, _contrato, null, "otro usuario del mismo Tenant TCE"),
            (_tce.Id, _gestorTce, _contrato, Guid.NewGuid(), "otro Tenant de origen"),
            (_otroTce.Id, _adminOtroTce, _deOtroTce, null, "otro Tenant TCE con su contrato"),
            (_otroTce.Id, _adminOtroTce, _contrato, null, "otro Tenant TCE con el contrato del testigo"),
        };
        foreach (var ajeno in ajenos)
        {
            var testigo = (await ReservarAsync(_tce.Id, _gestorTce, _contrato))!.Value;
            await using var contexto = Contexto(ajeno.Tenant, ajeno.Usuario, ajeno.Origen);
            await contexto.Database.OpenConnectionAsync();
            await using var transaccion = await contexto.Database.BeginTransactionAsync();
            (await LeerConTestigoAsync(contexto, ajeno.Contrato, testigo)).Should().BeEmpty(ajeno.Quien);

            (await TrazaBloqueadaAsync(testigo)).Should().BeFalse($"la llamada de {ajeno.Quien} no bloquea la traza");
            (await LeerConTestigoAsync(_tce.Id, _gestorTce, _contrato, testigo)).Should().HaveCount(3,
                $"su dueño lee con la transacción de {ajeno.Quien} todavía abierta");
            await transaccion.RollbackAsync();
        }

        // Control del instrumento: la llamada del dueño, en una transacción abierta, sí retiene la traza.
        var propio = (await ReservarAsync(_tce.Id, _gestorTce, _contrato))!.Value;
        await using (var contexto = Contexto(_tce.Id, _gestorTce))
        {
            await contexto.Database.OpenConnectionAsync();
            await using var transaccion = await contexto.Database.BeginTransactionAsync();
            (await LeerConTestigoAsync(contexto, _contrato, propio)).Should().HaveCount(3);
            (await TrazaBloqueadaAsync(propio)).Should().BeTrue("control: la sonda ve el bloqueo de fila de la v2");
            await transaccion.RollbackAsync();
        }
    }

    // Como propietario, en autocommit: si la traza está bloqueada, NOWAIT da 55P03; si no, el bloqueo se suelta al terminar.
    private async Task<bool> TrazaBloqueadaAsync(Guid testigo)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            """SELECT 1 FROM public."AccesosLecturaInbound" WHERE "Id" = @id FOR UPDATE NOWAIT""", conexion);
        comando.Parameters.AddWithValue("id", testigo);
        try
        {
            (await comando.ExecuteScalarAsync()).Should().Be(1, "control: la traza existe");
            return false;
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            return true;
        }
    }

    [Fact]
    public async Task Una_revocacion_entre_la_reserva_y_la_lectura_deja_la_traza_sin_datos()
    {
        var testigo = (await ReservarAsync(_tce.Id, _gestorTce, _contrato))!.Value;
        await using (var contexto = Contexto(_tec.Id, _adminTec))
        {
            contexto.RevocacionesLecturaTenantTce.Add(RevocacionLecturaTenantTce.Revocar(_tce.Id, _adminTec, DateTime.UtcNow));
            await contexto.SaveChangesAsync();
        }

        (await LeerConTestigoAsync(_tce.Id, _gestorTce, _contrato, testigo)).Should().BeEmpty("la v2 vuelve a pasar el gate C1 a C3");
        (await EstadoDeLaReservaAsync(testigo)).Should().Be(("committed", false), "residual declarado: queda una traza reservada sin datos");
    }

    private async Task<Guid?> ReservarAsync(Guid tenant, Guid usuario, Guid contrato, string tipo = "Asignaciones")
    {
        await using var contexto = Contexto(tenant, usuario);
        return await ReservarAsync(contexto, contrato, tipo);
    }

    // Por EF, para que la llamada pase por los interceptores del contexto firmado. El testigo sale como texto: NULL si no hay.
    private static async Task<Guid?> ReservarAsync(CaeManagerDbContext contexto, Guid contrato, string tipo = "Asignaciones")
    {
        var testigo = (await contexto.Database.SqlQueryRaw<string>(
            """SELECT public.app_inbound_reservar_lectura(@tipo, @contrato, NULL)::text AS "Value" """,
            new NpgsqlParameter("tipo", tipo), new NpgsqlParameter("contrato", contrato)).ToListAsync()).Single();
        return testigo is null ? null : Guid.Parse(testigo);
    }

    private async Task<List<Guid>> LeerConTestigoAsync(Guid tenant, Guid usuario, Guid contrato, Guid testigo, Guid? tenantOrigen = null)
    {
        await using var contexto = Contexto(tenant, usuario, tenantOrigen);
        return await LeerConTestigoAsync(contexto, contrato, testigo);
    }

    private static Task<List<Guid>> LeerConTestigoAsync(CaeManagerDbContext contexto, Guid contrato, Guid testigo) =>
        contexto.Database.SqlQueryRaw<Guid>(
            """SELECT "AsignacionId" AS "Value" FROM public.app_inbound_tce_asignaciones_del_contrato_v2(@contrato, @testigo)""",
            new NpgsqlParameter("contrato", contrato), new NpgsqlParameter("testigo", testigo)).ToListAsync();

    // Como propietario (no sujeto a RLS): el estado de la transacción de la reserva y si está consumida.
    private async Task<(string? Estado, bool Consumida)> EstadoDeLaReservaAsync(Guid testigo)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            """SELECT pg_xact_status("XidReserva")::text, "ConsumidaEnUtc" IS NOT NULL FROM public."AccesosLecturaInbound" WHERE "Id" = @id""",
            conexion);
        comando.Parameters.AddWithValue("id", testigo);
        await using var lector = await comando.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue("control: la traza existe");
        return (lector.IsDBNull(0) ? null : lector.GetString(0), lector.GetBoolean(1));
    }

    // Como propietario: sql es siempre un literal de este fichero que cambia la traza @id.
    private async Task ComoPropietarioAsync(string sql, Guid testigo)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(sql, conexion);
        comando.Parameters.AddWithValue("id", testigo);
        (await comando.ExecuteNonQueryAsync()).Should().Be(1);
    }

    private async Task<IReadOnlyList<AsignacionContratoTceLeida>> LeerAsync(Guid tenant, Guid usuario, Guid contrato)
    {
        await using var contexto = Contexto(tenant, usuario);
        return await new LectorAsignacionesContratoTceEnBase(contexto).AsignacionesDelContratoAsync(contrato);
    }

    // Identidad propietaria (no sujeta a RLS) con el filtro de EF del Tenant TEC: todas las trazas del Tenant propietario.
    private async Task<List<AccesoLecturaInbound>> TrazasAsync()
    {
        await using var contexto = Contexto(_tec.Id);
        return await contexto.AccesosLecturaInbound.ToListAsync();
    }

    private async Task<string> DecidirAsync(Guid asignacion, bool confirmar)
    {
        await using var contexto = Contexto(_tce.Id, _gestorTce);
        return (await contexto.Database.SqlQueryRaw<string>(
            """SELECT public.app_inbound_tce_decidir_asignacion(@contrato, @asignacion, @confirmar, false) AS "Value" """,
            new NpgsqlParameter("contrato", _contrato),
            new NpgsqlParameter("asignacion", asignacion),
            new NpgsqlParameter("confirmar", confirmar)).ToListAsync()).Single();
    }

    private async Task<Guid> ContratoVinculadoAsync(CaeManagerDbContext contexto, string propiaNombre, string propiaCif, string centroNombre)
    {
        var propia = new Empresa(propiaNombre, propiaCif);
        var contratistaLocal = Empresa.CrearComoContraparte("Empresa contratista", "B10380194");
        contexto.Empresas.AddRange(propia, contratistaLocal);
        var centro = new Centro(propia.Id, propia.Id, centroNombre);
        contexto.Centros.Add(centro);
        await contexto.SaveChangesAsync();
        var contrato = ContratoAcceso.Crear(propia.Id, centro.Id, contratistaLocal.Id, _hoy.AddDays(-10), null, null);
        contrato.VincularTenantContratista(_tec.Id);
        contexto.ContratosAcceso.Add(contrato);
        contexto.ProductosContratados.Add(LineaInboundVigente());
        await contexto.SaveChangesAsync();
        return contrato.Id;
    }

    private async Task<Guid> CentroDelContratoAsync(Guid contrato)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand("""SELECT "CentroId" FROM public."ContratosAcceso" WHERE "Id" = @id""", conexion);
        comando.Parameters.AddWithValue("id", contrato);
        return (Guid)(await comando.ExecuteScalarAsync())!;
    }

    private static ProductoContratado LineaInboundVigente() => ProductoContratado.Contratar(LineaProductoContratado.Inbound,
        Pagador, TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow);

    private static void Cuenta(CaeManagerDbContext contexto, Guid id, Guid tenantId, Guid rolId)
    {
        contexto.Users.Add(new ApplicationUser
        {
            Id = id,
            TenantId = tenantId,
            UserName = $"{id:N}@caemanager.local",
            NormalizedUserName = $"{id:N}@CAEMANAGER.LOCAL",
            Email = $"{id:N}@caemanager.local",
            NormalizedEmail = $"{id:N}@CAEMANAGER.LOCAL",
            NombreCompleto = "Usuario",
            EmailConfirmed = true,
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString()
        });
        contexto.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = rolId });
    }

    // Sin usuario: identidad propietaria (siembra). Con usuario: cae_app_runtime con contexto firmado.
    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null, Guid? tenantOrigen = null)
    {
        ICurrentUserService? usuarioActual = usuario is { } id ? new CurrentUserServiceFalso(id, Roles.Administrador, tenantOrigenId: tenantOrigen ?? tenantId) : null;
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            usuarioActual is null ? _cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"));
        opciones.AddInterceptors(new TenantSelladoInterceptor(tenant));
        if (usuarioActual is not null)
            opciones.AddInterceptors(new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(),
                usuarioActual, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new ConcurrenciaOptimistaInterceptor());
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
