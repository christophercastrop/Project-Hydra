using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratoAccesoPorId;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerDatosDeFilasContratoAcceso;
using CaeManager.Application.Inbound.Requisitos.Queries;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

/// <summary>
/// Contrato de acceso (Inbound M1) bajo <c>cae_app_runtime</c> con contexto firmado: el aislamiento por Tenant lo da RLS
/// y no solo el filtro de EF, el runtime no puede borrar filas (solo soft delete), la FK compuesta contra el Centro
/// rechaza un ClienteEmpresarialId que no sea el del Centro, y el listado traduce a SQL el criterio de vigencia. Al final,
/// las participaciones de IN-44 (varias Empresas contratistas por contrato) bajo el mismo runtime.
/// </summary>
public partial class ContratosAccesoBajoRuntimeTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly DateOnly _diaDeSiembra = DiaDeNegocio.Hoy();
    private readonly Tenant _propietario = new("Tenant propietario del Cliente empresarial");
    private readonly Tenant _ajeno = new("Tenant propietario ajeno");
    private readonly Guid _administrador = Guid.NewGuid();
    private readonly Guid _administradorAjeno = Guid.NewGuid();
    private Guid _cliente;
    private Guid _otroCliente;
    private Guid _centro;
    private Guid _contratista;
    private Guid _contratoVigente;
    private Guid _contratoCaducado;
    private Guid _contratoAjeno;
    private Guid _contratistaAjena;
    private Guid _segundaContratista;

    public async Task InitializeAsync()
    {
        var hoy = _diaDeSiembra;
        await using (var contexto = Contexto(_propietario.Id))
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.AddRange(_propietario, _ajeno);
            var roles = await contexto.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
            Cuenta(contexto, _administrador, _propietario.Id, roles[Roles.Administrador]);
            Cuenta(contexto, _administradorAjeno, _ajeno.Id, roles[Roles.Administrador]);
            var cliente = Empresa.CrearComoCliente("Cliente empresarial titular", "B10380186", false, null, null);
            var otroCliente = Empresa.CrearComoCliente("Otro Cliente empresarial", "B10380202", false, null, null);
            var contratista = new Empresa("Empresa contratista", "B10380194");
            // Contraparte libre (EsPropia = false): una Empresa propia nunca es elegible como Empresa contratista.
            var segunda = Empresa.CrearComoContraparte("Segunda Empresa contratista", "B10380210");
            contexto.Empresas.AddRange(cliente, otroCliente, contratista, segunda);
            _segundaContratista = segunda.Id;
            var centro = new Centro(cliente.Id, cliente.Id, "Centro de trabajo del titular");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();
            var vigente = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, hoy.AddDays(-10), hoy.AddDays(10), null);
            var caducado = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, hoy.AddDays(-60), hoy.AddDays(-1), null);
            contexto.ContratosAcceso.AddRange(vigente, caducado);
            await contexto.SaveChangesAsync();
            _cliente = cliente.Id; _otroCliente = otroCliente.Id; _centro = centro.Id; _contratista = contratista.Id;
            _contratoVigente = vigente.Id; _contratoCaducado = caducado.Id;
        }
        await using (var contexto = Contexto(_ajeno.Id))
        {
            var cliente = Empresa.CrearComoCliente("Cliente empresarial ajeno", "B10380186", false, null, null);
            // Contraparte libre: así la denegación entre Tenants la decide el Tenant, no la inelegibilidad de una Empresa propia.
            var contratista = Empresa.CrearComoContraparte("Empresa contratista ajena", "B10380194");
            contexto.Empresas.AddRange(cliente, contratista);
            var centro = new Centro(cliente.Id, cliente.Id, "Centro de trabajo ajeno");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();
            var ajeno = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, hoy.AddDays(-10), null, null);
            contexto.ContratosAcceso.Add(ajeno);
            await contexto.SaveChangesAsync();
            _contratoAjeno = ajeno.Id;
            _contratistaAjena = contratista.Id;
        }
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task El_contrato_de_otro_Tenant_es_invisible_bajo_runtime_aunque_se_quite_el_filtro_de_EF()
    {
        await using var contexto = Contexto(_propietario.Id, _administrador);
        (await contexto.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");

        (await contexto.ContratosAcceso.IgnoreQueryFilters().AnyAsync(c => c.Id == _contratoVigente))
            .Should().BeTrue("control positivo: el contrato del propio Tenant se ve");
        (await contexto.ContratosAcceso.IgnoreQueryFilters().AnyAsync(c => c.Id == _contratoAjeno))
            .Should().BeFalse("RLS oculta la fila del Tenant ajeno sin ayuda del filtro de EF");

        await using var contextoAjeno = Contexto(_ajeno.Id, _administradorAjeno);
        (await contextoAjeno.ContratosAcceso.IgnoreQueryFilters().Select(c => c.Id).ToListAsync())
            .Should().Equal([_contratoAjeno], "y al revés: desde el Tenant ajeno solo se ve el suyo");
    }

    [Fact]
    public async Task El_runtime_no_puede_borrar_contratos_solo_darlos_de_baja()
    {
        await using var contexto = Contexto(_propietario.Id, _administrador);

        var borrado = () => contexto.Database.ExecuteSqlRawAsync("DELETE FROM \"ContratosAcceso\";");
        (await borrado.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, "la migración no concede DELETE a cae_app_runtime");

        // Control positivo: la baja lógica (UPDATE) sí pasa.
        var contrato = await contexto.ContratosAcceso.SingleAsync(c => c.Id == _contratoCaducado);
        contrato.MarcarComoEliminado(_administrador);
        await contexto.SaveChangesAsync();
        (await contexto.ContratosAcceso.IgnoreQueryFilters().SingleAsync(c => c.Id == _contratoCaducado)).EstaEliminado.Should().BeTrue();
    }

    [Fact]
    public async Task La_base_rechaza_un_contrato_cuyo_Cliente_empresarial_no_es_el_del_Centro()
    {
        await using var contexto = Contexto(_propietario.Id, _administrador);
        var hoy = DiaDeNegocio.Hoy();

        // Control positivo: con el Cliente empresarial del Centro, el mismo alta pasa.
        contexto.ContratosAcceso.Add(ContratoAcceso.Crear(_cliente, _centro, _contratista, hoy, null, null));
        await contexto.SaveChangesAsync();

        contexto.ContratosAcceso.Add(ContratoAcceso.Crear(_otroCliente, _centro, _contratista, hoy, null, null));
        var guardar = () => contexto.SaveChangesAsync();
        (await guardar.Should().ThrowAsync<DbUpdateException>())
            .WithInnerException<PostgresException>()
            .Which.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation,
                "la FK compuesta (TenantId, CentroId, ClienteEmpresarialId) contra Centros lo hace irrepresentable");
    }

    [Fact]
    public async Task Un_INSERT_por_SQL_con_el_TenantId_de_otro_Tenant_lo_rechaza_el_WITH_CHECK()
    {
        await using var contexto = Contexto(_propietario.Id, _administrador);
        var hoy = DiaDeNegocio.Hoy();
        Task<int> Insertar(Guid tenantId) => contexto.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ContratosAcceso" ("Id", "TenantId", "ClienteEmpresarialId", "CentroId", "EmpresaContratistaId",
                "FechaInicio", "Version", "CreadoEnUtc", "EstaEliminado")
            VALUES ({Guid.NewGuid()}, {tenantId}, {_cliente}, {_centro}, {_contratista}, {hoy}, {Guid.NewGuid()}, now(), false);
            """);

        var ajeno = () => Insertar(_ajeno.Id);
        (await ajeno.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege,
                "la política aislamiento_tenant no deja escribir una fila con otro TenantId (new row violates row-level security)");

        // Control positivo: la misma fila con el TenantId del contexto entra.
        (await Insertar(_propietario.Id)).Should().Be(1);
    }

    [Fact]
    public async Task Soporte_lee_los_contratos_de_su_Tenant_y_no_puede_insertar()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        var contextoFirmado = await ContextoRlsDePruebas.FirmarAsync(conexion, tenantId: _propietario.Id);
        await using (var preparar = conexion.CreateCommand())
        {
            preparar.CommandText = "SELECT set_config('app.contexto', @contexto, true); SET LOCAL ROLE cae_app_soporte;";
            preparar.Parameters.AddWithValue("contexto", contextoFirmado);
            await preparar.ExecuteNonQueryAsync();
        }

        await using (var leer = conexion.CreateCommand())
        {
            leer.CommandText = "SELECT count(*) FROM \"ContratosAcceso\";";
            ((long)(await leer.ExecuteScalarAsync())!).Should().Be(2, "Soporte lee los dos contratos del Tenant propietario y no el ajeno");
        }

        await using var escribir = conexion.CreateCommand();
        escribir.CommandText = """
            INSERT INTO "ContratosAcceso" ("Id", "TenantId", "ClienteEmpresarialId", "CentroId", "EmpresaContratistaId",
                "FechaInicio", "Version", "CreadoEnUtc", "EstaEliminado")
            VALUES (@id, @tenant, @cliente, @centro, @contratista, @inicio, @version, now(), false);
            """;
        escribir.Parameters.AddWithValue("id", Guid.NewGuid());
        escribir.Parameters.AddWithValue("tenant", _propietario.Id);
        escribir.Parameters.AddWithValue("cliente", _cliente);
        escribir.Parameters.AddWithValue("centro", _centro);
        escribir.Parameters.AddWithValue("contratista", _contratista);
        escribir.Parameters.AddWithValue("inicio", DiaDeNegocio.Hoy());
        escribir.Parameters.AddWithValue("version", Guid.NewGuid());
        (await FluentActions.Awaiting(() => escribir.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, "la migración solo concede SELECT a cae_app_soporte");
    }

    [Fact]
    public async Task La_base_rechaza_una_Empresa_contratista_de_otro_Tenant()
    {
        await using var contexto = Contexto(_propietario.Id, _administrador);
        var hoy = DiaDeNegocio.Hoy();

        // Control positivo: con la Empresa contratista del propio Tenant, el mismo alta pasa.
        contexto.ContratosAcceso.Add(ContratoAcceso.Crear(_cliente, _centro, _contratista, hoy, null, null));
        await contexto.SaveChangesAsync();

        contexto.ContratosAcceso.Add(ContratoAcceso.Crear(_cliente, _centro, _contratistaAjena, hoy, null, null));
        var guardar = () => contexto.SaveChangesAsync();
        (await guardar.Should().ThrowAsync<DbUpdateException>())
            .WithInnerException<PostgresException>()
            .Which.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation,
                "la FK (TenantId, EmpresaContratistaId) contra Empresas no casa con una Empresa de otro Tenant");
    }

    [Theory]
    [InlineData("CK_ContratosAcceso_FinNoAnteriorAlInicio")]
    [InlineData("CK_ContratosAcceso_CierreNoAnteriorAlInicio")]
    [InlineData("CK_ContratosAcceso_ContratistaDistintaDelCliente")]
    public async Task Un_UPDATE_por_SQL_que_rompe_una_invariante_lo_rechaza_su_CHECK(string restriccion)
    {
        await using var contexto = Contexto(_propietario.Id, _administrador);

        // Control positivo: el borde permitido del fin (el mismo día del inicio) pasa. El del cierre va al final: escrito el
        // cierre, TR_ContratosAcceso_CierreIrreversible rechazaría cualquier cambio posterior antes de que llegue el CHECK.
        (await contexto.Database.ExecuteSqlAsync(
            $"UPDATE \"ContratosAcceso\" SET \"FechaFin\" = \"FechaInicio\" WHERE \"Id\" = {_contratoVigente};"))
            .Should().Be(1);

        var sql = restriccion switch
        {
            "CK_ContratosAcceso_FinNoAnteriorAlInicio" =>
                "UPDATE \"ContratosAcceso\" SET \"FechaFin\" = \"FechaInicio\" - 1 WHERE \"Id\" = {0};",
            "CK_ContratosAcceso_CierreNoAnteriorAlInicio" =>
                "UPDATE \"ContratosAcceso\" SET \"FechaCierreReal\" = \"FechaInicio\" - 1 WHERE \"Id\" = {0};",
            _ => "UPDATE \"ContratosAcceso\" SET \"EmpresaContratistaId\" = \"ClienteEmpresarialId\" WHERE \"Id\" = {0};",
        };
        var romper = () => contexto.Database.ExecuteSqlRawAsync(sql, _contratoVigente);
        var error = (await romper.Should().ThrowAsync<PostgresException>()).Which;
        error.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        error.ConstraintName.Should().Be(restriccion);

        // Control positivo del cierre: el mismo día del inicio pasa.
        (await contexto.Database.ExecuteSqlAsync(
            $"UPDATE \"ContratosAcceso\" SET \"FechaCierreReal\" = \"FechaInicio\" WHERE \"Id\" = {_contratoVigente};"))
            .Should().Be(1);
    }

    [Fact]
    public async Task Solo_se_materializan_las_participaciones_de_la_pagina_visible()
    {
        var observador = new ParticipacionesLeidas();
        await using var contexto = Contexto(_propietario.Id, _administrador, observador);
        var politica = PoliticaNotaInternaPruebas.Con(Roles.Administrador);
        var handler = new ObtenerContratosAccesoQueryHandler(contexto, new AlcanceDatosServiceFalso([_cliente]),
            politica, new AutorizacionInboundQuePermite(),
            RecuentoAsignacionesPruebas.Para(_propietario.Id, _administrador));

        var indice = await handler.Handle(new() { SoloIndice = true }, default);
        var proximos = await handler.Handle(new(SoloProximosAVencer: true) { SoloIndice = true }, default);
        indice.Select(c => c.Id).Should().Equal(_contratoCaducado, _contratoVigente);
        proximos.Select(c => c.Id).Should().Equal(_contratoVigente);
        indice.Should().OnlyContain(c => !c.ParticipacionesCargadas && c.Participaciones.Count == 0);
        // Mutación: hacer Include también al contar, aunque el DTO descarte las participaciones.
        observador.Ids.Should().BeEmpty();

        var seleccion = new ObtenerContratosAccesoQuery { IdsPagina = [_contratoVigente, _contratoAjeno] };
        var pagina = await handler.Handle(seleccion, default);
        // Mutación: aplicar los identificadores después de materializar el listado completo.
        pagina.Single().ParticipacionesCargadas.Should().BeTrue();
        observador.Ids.Should().Equal(pagina.Single().Participaciones.Single().Id);
        var sinCartera = new ObtenerContratosAccesoQueryHandler(contexto, new AlcanceDatosServiceFalso([]),
            politica, new AutorizacionInboundQuePermite(),
            RecuentoAsignacionesPruebas.Para(_propietario.Id, _administrador));
        (await sinCartera.Handle(seleccion, default)).Should().BeEmpty();

        var todos = await handler.Handle(new(), default);
        pagina.Should().BeEquivalentTo(todos.Skip(1), opciones => opciones.WithStrictOrdering());
        indice.Should().BeEquivalentTo(todos, opciones => opciones.WithStrictOrdering()
            .Excluding(c => c.Participaciones).Excluding(c => c.ParticipacionesCargadas));
    }

    private sealed class ParticipacionesLeidas : IMaterializationInterceptor
    {
        public List<Guid> Ids { get; } = [];

        public object InitializedInstance(MaterializationInterceptionData datos, object entidad)
        {
            if (entidad is ParticipacionContratoAcceso participacion)
                Ids.Add(participacion.Id);
            return entidad;
        }
    }

    [Fact]
    public async Task G2_La_ficha_del_contrato_solo_se_lee_en_el_Tenant_propietario()
    {
        await using var contexto = Contexto(_propietario.Id, _administrador);
        var usuario = new CurrentUserServiceFalso(_administrador, Roles.Administrador, tenantOrigenId: _propietario.Id);
        var tenant = new TenantActualAmbiental { TenantId = _propietario.Id };
        var sesion = new SesionPrivilegiadaAusente();
        // La capacidad se concede en ambos casos para comprobar el aislamiento con el mismo permiso.
        var handler = new ObtenerContratoAccesoPorIdQueryHandler(contexto,
            new AlcanceDatosService(contexto, usuario, tenant, sesion),
            new PoliticaNotaInterna(usuario, sesion, tenant), new AutorizacionInboundQuePermite());

        var propia = await handler.Handle(new ObtenerContratoAccesoPorIdQuery(_contratoVigente), default);
        propia!.Participaciones.Select(p => p.EmpresaContratistaId).Should().Equal([_contratista]);
        (await handler.Handle(new ObtenerContratoAccesoPorIdQuery(_contratoAjeno), default)).Should().BeNull();

        await using var otro = Contexto(_ajeno.Id, _administradorAjeno);
        (await otro.ContratosAcceso.SingleAsync(c => c.Id == _contratoAjeno)).TenantId.Should().Be(_ajeno.Id);
    }

    [Fact]
    public async Task El_listado_traduce_a_SQL_el_filtro_de_vigencia_y_respeta_el_Tenant()
    {
        await using var contexto = Contexto(_propietario.Id, _administrador);
        var usuario = new CurrentUserServiceFalso(_administrador, Roles.Administrador, tenantOrigenId: _propietario.Id);
        var tenant = new TenantActualAmbiental { TenantId = _propietario.Id };
        var alcance = new AlcanceDatosService(contexto, usuario, tenant, new SesionPrivilegiadaAusente());
        var handler = new ObtenerContratosAccesoQueryHandler(contexto, alcance, new PoliticaNotaInterna(usuario, new SesionPrivilegiadaAusente(), tenant), new AutorizacionInboundQuePermite(),
            RecuentoAsignacionesPruebas.Para(_propietario.Id, _administrador));

        (await handler.Handle(new ObtenerContratosAccesoQuery(CentroId: _centro), CancellationToken.None))
            .Select(c => c.Id).Should().Equal(_contratoCaducado, _contratoVigente);
        var vencidos = await handler.Handle(new ObtenerContratosAccesoQuery(CentroId: _centro)
        { SoloIndice = true, SoloVencidosSinCierre = true }, CancellationToken.None);
        vencidos.Should().ContainSingle(c => c.Id == _contratoCaducado && c.VencidoSinCierre);
        var vigentes = await handler.Handle(
            new ObtenerContratosAccesoQuery(_centro, _contratista, DiaDeNegocio.Hoy()), CancellationToken.None);
        vigentes.Select(c => c.Id).Should().Equal([_contratoVigente]);
        vigentes.Single().VigenteHoy.Should().BeTrue();
        // IN-44, parte 2a: el listado carga las participaciones (Include en EF real, no el grafo del doble en memoria).
        vigentes.Single().Participaciones.Should().ContainSingle()
            .Which.Should().Match<ParticipacionContratoAccesoDto>(p =>
                p.EmpresaContratistaId == _contratista && p.Estado == EstadoParticipacionContrato.Activa);
        (await handler.Handle(new ObtenerContratosAccesoQuery(), CancellationToken.None))
            .Select(c => c.Id).Should().NotContain(_contratoAjeno);

        // El uso de plantillas: las lecturas en lote de Actividades no anuladas y de riesgos Validados de los contratos
        // visibles (Contains sobre la lista de Id y Distinct) van a PostgreSQL bajo el runtime.
        var deCentro = new PlantillaRequisitosResumenDto(Guid.NewGuid(), TipoPlantillaRequisitos.DeCentro, _centro, true, 0, Guid.NewGuid());
        var conUso = await handler.Handle(new ObtenerContratosAccesoQuery(CentroId: _centro) { Plantillas = [deCentro] }, CancellationToken.None);
        conUso.Select(c => c.Id).Should().BeEquivalentTo([_contratoVigente, _contratoCaducado]);
        conUso.Should().OnlyContain(c => c.PlantillaIds != null && c.PlantillaIds.SequenceEqual(new[] { deCentro.Id }));

        var porId = await new ObtenerContratoAccesoPorIdQueryHandler(contexto, alcance, new PoliticaNotaInterna(usuario, new SesionPrivilegiadaAusente(), tenant), new AutorizacionInboundQuePermite())
            .Handle(new ObtenerContratoAccesoPorIdQuery(_contratoVigente), CancellationToken.None);
        porId!.Participaciones.Select(p => p.EmpresaContratistaId).Should().Equal([_contratista]);
    }

    [Fact]
    public async Task La_ficha_lee_los_nombres_en_una_consulta_y_solo_del_Tenant_TCE_actual()
    {
        Guid inicial, segunda;
        await using (var escritura = Contexto(_propietario.Id, _administrador))
        {
            var contrato = await escritura.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contratoVigente);
            inicial = contrato.Participaciones.Single().Id;
            segunda = contrato.AnadirParticipacion(_segundaContratista, DiaDeNegocio.Hoy()).Id;
            await escritura.SaveChangesAsync();
        }

        async Task<DatosFilaContratoAccesoDto> LeerAsync(Guid tenantId, Guid usuarioId, params Guid[] empresasVisibles)
        {
            var contador = new ContadorLecturas();
            await using var contexto = Contexto(tenantId, usuarioId, contador);
            var usuario = new CurrentUserServiceFalso(usuarioId, Roles.Administrador, tenantOrigenId: tenantId,
                papel: PapelActivo.TenantDeOrigen);
            var handler = new ObtenerDatosDeFilasContratoAccesoQueryHandler(contexto, contexto, contexto,
                new AlcanceDatosServiceFalso(empresaIds: empresasVisibles), new AutorizacionInboundQuePermite(),
                new TenantActualAmbiental { TenantId = tenantId }, usuario);
            var consulta = new ObtenerDatosDeFilasContratoAccesoQuery([_contratoVigente, _contratoAjeno])
            {
                IncluirNombresDeParticipaciones = true
            };

            var filas = await handler.Handle(consulta, CancellationToken.None);

            contador.Lecturas.Should().Be(1);
            return filas.Should().ContainSingle().Which;
        }

        var propia = await LeerAsync(_propietario.Id, _administrador, _contratista, _segundaContratista, _contratistaAjena);
        propia.ContratoAccesoId.Should().Be(_contratoVigente);
        propia.NombresPorParticipacion.Should().BeEquivalentTo(new Dictionary<Guid, string>
        {
            [inicial] = "Empresa contratista",
            [segunda] = "Segunda Empresa contratista"
        });

        var acotada = await LeerAsync(_propietario.Id, _administrador, _segundaContratista);
        acotada.EmpresaNombre.Should().BeNull();
        acotada.NombresPorParticipacion.Should().BeEquivalentTo(new Dictionary<Guid, string> { [segunda] = "Segunda Empresa contratista" });

        var ajena = await LeerAsync(_ajeno.Id, _administradorAjeno, _contratista, _segundaContratista, _contratistaAjena);
        ajena.ContratoAccesoId.Should().Be(_contratoAjeno);
        ajena.NombresPorParticipacion!.Values.Should().Equal("Empresa contratista ajena");
    }

    [Fact]
    public async Task El_indice_lee_en_un_lote_la_segunda_Empresa_anulada_solo_para_quien_puede_verla()
    {
        var otraPersona = Guid.NewGuid();
        await using (var altas = Contexto(_propietario.Id))
        {
            var rol = await altas.Roles.SingleAsync(r => r.Name == Roles.Administrador);
            Cuenta(altas, otraPersona, _propietario.Id, rol.Id);
            await altas.SaveChangesAsync();
        }
        await using (var escritura = Contexto(_propietario.Id, _administrador))
        {
            var contrato = await escritura.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contratoVigente);
            contrato.AnadirParticipacion(_segundaContratista, _diaDeSiembra.AddDays(3));
            await escritura.SaveChangesAsync();
            contrato.AnularParticipacion(_segundaContratista, _administrador, DateTime.UtcNow);
            await escritura.SaveChangesAsync();
        }

        async Task<DatosFilaContratoAccesoDto> LeerAsync(Guid usuarioId, params Guid[] empresasVisibles)
        {
            var contador = new ContadorLecturas();
            await using var contexto = Contexto(_propietario.Id, usuarioId, contador);
            var usuario = new CurrentUserServiceFalso(usuarioId, Roles.Administrador, tenantOrigenId: _propietario.Id,
                papel: PapelActivo.TenantDeOrigen);
            var handler = new ObtenerDatosDeFilasContratoAccesoQueryHandler(contexto, contexto, contexto,
                new AlcanceDatosServiceFalso(empresaIds: empresasVisibles), new AutorizacionInboundQuePermite(),
                new TenantActualAmbiental { TenantId = _propietario.Id }, usuario);
            var consulta = new ObtenerDatosDeFilasContratoAccesoQuery([_contratoVigente, _contratoCaducado, _contratoAjeno])
            {
                IncluirEmpresasParaBusqueda = true
            };

            var filas = await handler.Handle(consulta, CancellationToken.None);

            contador.Lecturas.Should().Be(1);
            filas.Select(f => f.ContratoAccesoId).Should().BeEquivalentTo([_contratoVigente, _contratoCaducado]);
            filas.Single(f => f.ContratoAccesoId == _contratoCaducado).EmpresasParaBusqueda.Should()
                .Equal(new EmpresaParaBusquedaDto("Empresa contratista", "B10380194"));
            return filas.Single(f => f.ContratoAccesoId == _contratoVigente);
        }

        var completa = await LeerAsync(_administrador, _contratista, _segundaContratista);
        completa.EmpresasParaBusqueda.Should().BeEquivalentTo([
            new EmpresaParaBusquedaDto("Empresa contratista", "B10380194"),
            new EmpresaParaBusquedaDto("Segunda Empresa contratista", null)
        ]);
        var acotada = await LeerAsync(otraPersona, _contratista);
        acotada.EmpresasParaBusqueda.Should().Equal(new EmpresaParaBusquedaDto("Empresa contratista", "B10380194"));
    }

    private sealed class ContadorLecturas : DbCommandInterceptor
    {
        public int Lecturas { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Lecturas++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task Los_datos_de_las_filas_se_traducen_a_SQL_y_no_cruzan_de_Tenant()
    {
        await using var contexto = Contexto(_propietario.Id, _administrador);
        var usuario = new CurrentUserServiceFalso(_administrador, Roles.Administrador, tenantOrigenId: _propietario.Id,
            papel: PapelActivo.TenantDeOrigen);
        var tenant = new TenantActualAmbiental { TenantId = _propietario.Id };
        var alcance = new AlcanceDatosService(contexto, usuario, tenant, new SesionPrivilegiadaAusente());
        var handler = new ObtenerDatosDeFilasContratoAccesoQueryHandler(
            contexto, contexto, contexto, alcance, new AutorizacionInboundQuePermite(), tenant, usuario);

        // Los tres LEFT JOIN, el Contains sobre la lista de Ids y la proyección con nulos van a PostgreSQL bajo el runtime.
        var datos = await handler.Handle(
            new ObtenerDatosDeFilasContratoAccesoQuery([_contratoVigente, _contratoCaducado, _contratoAjeno]), CancellationToken.None);

        datos.Select(d => d.ContratoAccesoId).Should().BeEquivalentTo([_contratoVigente, _contratoCaducado],
            "el contrato del Tenant ajeno no aporta fila aunque se pida por su Id");
        datos.Should().AllBeEquivalentTo(new
        {
            EmpresaNombre = "Empresa contratista",
            EmpresaCif = "B10380194",
            CentroNombre = "Centro de trabajo del titular",
            ClienteEmpresarialNombre = "Cliente empresarial titular",
        });

        // Con cartera acotada, el filtro de Clientes empresariales y el de Centros también van a SQL.
        Task<IReadOnlyList<DatosFilaContratoAccesoDto>> ConCartera(IReadOnlyList<Guid> clientes, IReadOnlyList<Guid> centros) =>
            new ObtenerDatosDeFilasContratoAccesoQueryHandler(contexto, contexto, contexto,
                    new AlcanceDatosServiceFalso(clienteIds: clientes, centroIds: centros, empresaIds: [_contratista]),
                    new AutorizacionInboundQuePermite(), tenant, usuario)
                .Handle(new ObtenerDatosDeFilasContratoAccesoQuery([_contratoVigente, _contratoCaducado]), CancellationToken.None);

        (await ConCartera([_cliente], [_centro])).Should().HaveCount(2)
            .And.OnlyContain(d => d.CentroNombre == "Centro de trabajo del titular" && d.EmpresaCif == "B10380194");
        (await ConCartera([_cliente], [Guid.NewGuid()])).Should().HaveCount(2)
            .And.OnlyContain(d => d.EmpresaNombre == "Empresa contratista" && d.CentroNombre == null && d.ClienteEmpresarialNombre == null,
                "un Centro fuera del ámbito efectivo no aporta su nombre ni el de su Cliente empresarial");
        (await ConCartera([_otroCliente], [_centro])).Should().BeEmpty("el contrato de un Cliente empresarial fuera de la cartera no aporta fila");
    }

    // ── B-05: estado, condiciones e historial de vigencia ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Un_alta_de_la_ranura_anterior_sin_Estado_nace_Activo_y_el_dominio_lo_lee()
    {
        await using var contexto = Contexto(_propietario.Id, _administrador);
        var id = Guid.NewGuid();

        // El INSERT de la versión anterior, que no conoce las columnas de B-05.
        (await contexto.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ContratosAcceso" ("Id", "TenantId", "ClienteEmpresarialId", "CentroId", "EmpresaContratistaId",
                "FechaInicio", "Version", "CreadoEnUtc", "EstaEliminado")
            VALUES ({id}, {_propietario.Id}, {_cliente}, {_centro}, {_contratista}, {DiaDeNegocio.Hoy()}, {Guid.NewGuid()}, now(), false);
            """)).Should().Be(1);

        var leido = await contexto.ContratosAcceso.SingleAsync(c => c.Id == id);
        leido.Estado.Should().Be(EstadoContratoAcceso.Activo, "el DEFAULT de la columna es lo que daba de alta la versión anterior");
        leido.Condiciones.Should().Be(CondicionesContratoAcceso.SinFijar);
        leido.VigenteEn(DiaDeNegocio.Hoy()).Should().BeTrue();
    }

    [Fact]
    public async Task Un_Reabrir_de_la_ranura_anterior_sobre_un_contrato_finalizado_lo_rechaza_la_base()
    {
        await using var contexto = Contexto(_propietario.Id, _administrador);
        var contrato = await contexto.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente);
        contrato.Finalizar(DiaDeNegocio.Hoy());
        await contexto.SaveChangesAsync();

        var reabrir = () => contexto.Database.ExecuteSqlAsync(
            $"UPDATE \"ContratosAcceso\" SET \"FechaCierreReal\" = NULL WHERE \"Id\" = {_contratoVigente};");
        var error = (await reabrir.Should().ThrowAsync<PostgresException>()).Which;
        error.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        error.ConstraintName.Should().Be("TR_ContratosAcceso_CierreIrreversible", "D-21 retira Reabrir, también por la puerta de atrás");
    }

    [Theory]
    [InlineData("NULL")]                          // el Reabrir de la ranura anterior
    [InlineData("\"FechaCierreReal\" + 1")]       // retrasar el cierre amplía el acceso
    [InlineData("\"FechaCierreReal\" - 1")]       // tampoco adelantarlo: el cierre escrito no cambia
    public async Task Un_cierre_que_escribio_la_ranura_anterior_tampoco_se_quita_ni_cambia_bajo_runtime(string nuevoCierre)
    {
        // Lo que Codex vio: tras la migración, el Cerrar de la ranura anterior deja Estado = 'Activo' con cierre real, y el
        // CHECK de Finalizado con cierre no lo cubre. El disparador sí, sea cual sea la columna Estado.
        var hoy = DiaDeNegocio.Hoy();
        await using var contexto = Contexto(_propietario.Id, _administrador);
        (await contexto.Database.ExecuteSqlAsync(
            $"UPDATE \"ContratosAcceso\" SET \"FechaCierreReal\" = {hoy} WHERE \"Id\" = {_contratoVigente};"))
            .Should().Be(1, "control: escribir el cierre sobre un contrato sin cierre (Cerrar) sigue valiendo");
        (await contexto.Database.ExecuteSqlAsync(
            $"UPDATE \"ContratosAcceso\" SET \"FechaCierreReal\" = {hoy}, \"Notas\" = 'Otra nota' WHERE \"Id\" = {_contratoVigente};"))
            .Should().Be(1, "control: reescribir el mismo cierre al editar otra columna no lo cambia");

        var sql = nuevoCierre switch
        {
            "NULL" => "UPDATE \"ContratosAcceso\" SET \"FechaCierreReal\" = NULL WHERE \"Id\" = {0};",
            "\"FechaCierreReal\" + 1" => "UPDATE \"ContratosAcceso\" SET \"FechaCierreReal\" = \"FechaCierreReal\" + 1 WHERE \"Id\" = {0};",
            _ => "UPDATE \"ContratosAcceso\" SET \"FechaCierreReal\" = \"FechaCierreReal\" - 1 WHERE \"Id\" = {0};",
        };
        var cambiar = () => contexto.Database.ExecuteSqlRawAsync(sql, _contratoVigente);
        var error = (await cambiar.Should().ThrowAsync<PostgresException>()).Which;
        error.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        error.ConstraintName.Should().Be("TR_ContratosAcceso_CierreIrreversible");

        await using var lectura = Contexto(_propietario.Id, _administrador);
        var contrato = await lectura.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente);
        contrato.FechaCierreReal.Should().Be(hoy);
        contrato.Estado.Should().Be(EstadoContratoAcceso.Activo, "la ranura anterior no toca la columna Estado");
    }

    [Theory]
    [InlineData("FechaFin")]             // el Actualizar de la ranura anterior amplía el fin, que ya pasó
    [InlineData("FechaFinNula")]         // o lo quita: indefinido hasta el cierre
    [InlineData("FechaInicio")]          // adelantar el inicio amplía el acceso hacia atrás
    [InlineData("Estado")]               // un cerrado no cambia de estado (salvo Activo → Finalizado)
    public async Task Un_contrato_cerrado_no_cambia_sus_fechas_de_vigencia_ni_su_estado_bajo_runtime(string columna)
    {
        // Lo que vio Codex en la ronda 3: un contrato cuyo fin fue ayer se finaliza con cierre futuro (la ranura nueva lo
        // admite) y después el Actualizar de la ranura anterior, que no mira el cierre, amplía FechaFin. Sin el disparador,
        // la auxiliar volvería a dar lectura entre Tenants hasta el cierre.
        var hoy = _diaDeSiembra;
        await using (var contexto = Contexto(_propietario.Id, _administrador))
        {
            var caducado = await contexto.ContratosAcceso.SingleAsync(c => c.Id == _contratoCaducado);
            caducado.FechaFin.Should().Be(hoy.AddDays(-1), "precondición: el fin contratado fue ayer");
            caducado.Finalizar(hoy.AddDays(10));
            await contexto.SaveChangesAsync();
        }

        await using var runtime = Contexto(_propietario.Id, _administrador);
        (await runtime.Database.ExecuteSqlAsync(
            $"UPDATE \"ContratosAcceso\" SET \"Notas\" = 'Nota tras el cierre', \"FechaFin\" = {hoy.AddDays(-1)} WHERE \"Id\" = {_contratoCaducado};"))
            .Should().Be(1, "control: editar otra columna y reescribir el mismo fin sigue valiendo");

        var sql = columna switch
        {
            "FechaFin" => "UPDATE \"ContratosAcceso\" SET \"FechaFin\" = \"FechaFin\" + 30 WHERE \"Id\" = {0};",
            "FechaFinNula" => "UPDATE \"ContratosAcceso\" SET \"FechaFin\" = NULL WHERE \"Id\" = {0};",
            "FechaInicio" => "UPDATE \"ContratosAcceso\" SET \"FechaInicio\" = \"FechaInicio\" - 30 WHERE \"Id\" = {0};",
            _ => "UPDATE \"ContratosAcceso\" SET \"Estado\" = 'Activo' WHERE \"Id\" = {0};",
        };
        var cambiar = () => runtime.Database.ExecuteSqlRawAsync(sql, _contratoCaducado);
        var error = (await cambiar.Should().ThrowAsync<PostgresException>()).Which;
        error.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        error.ConstraintName.Should().Be("TR_ContratosAcceso_CierreIrreversible");

        await using var lectura = Contexto(_propietario.Id, _administrador);
        var contrato = await lectura.ContratosAcceso.SingleAsync(c => c.Id == _contratoCaducado);
        contrato.FechaInicio.Should().Be(hoy.AddDays(-60));
        contrato.FechaFin.Should().Be(hoy.AddDays(-1));
        contrato.FechaCierreReal.Should().Be(hoy.AddDays(10));
        contrato.Estado.Should().Be(EstadoContratoAcceso.Finalizado);
        contrato.VigenteEn(hoy).Should().BeFalse("el fin contratado ya pasó, aunque el cierre sea futuro");
    }

    [Fact]
    public async Task Un_cierre_de_la_ranura_anterior_se_puede_normalizar_de_Activo_a_Finalizado_y_no_volver()
    {
        // La única transición de estado que el disparador deja a un contrato cerrado: la normalización de los cierres que
        // escribió la ranura anterior con Estado = 'Activo'. No amplía nada: los dos dan acceso hasta el cierre.
        var hoy = DiaDeNegocio.Hoy();
        await using var contexto = Contexto(_propietario.Id, _administrador);
        (await contexto.Database.ExecuteSqlAsync(
            $"UPDATE \"ContratosAcceso\" SET \"FechaCierreReal\" = {hoy} WHERE \"Id\" = {_contratoVigente};")).Should().Be(1);
        (await contexto.Database.ExecuteSqlAsync(
            $"UPDATE \"ContratosAcceso\" SET \"Estado\" = 'Finalizado' WHERE \"Id\" = {_contratoVigente};"))
            .Should().Be(1, "Activo → Finalizado sobre un cerrado sigue valiendo");

        var volver = () => contexto.Database.ExecuteSqlAsync(
            $"UPDATE \"ContratosAcceso\" SET \"Estado\" = 'Activo' WHERE \"Id\" = {_contratoVigente};");
        (await volver.Should().ThrowAsync<PostgresException>()).Which.ConstraintName
            .Should().Be("TR_ContratosAcceso_CierreIrreversible", "Finalizado → Activo no");
    }

    [Theory]
    [InlineData("Suspendido", "Finalizado")]           // finalizar un suspendido le devolvería el acceso hasta el cierre
    [InlineData("Cancelado", "Finalizado")]            // un Cerrar de la ranura anterior sobre un Cancelado no lo hace Finalizado
    [InlineData("PendienteDeConfirmar", "Finalizado")]
    [InlineData("Rechazado", "Activo")]
    [InlineData("Activo", "Suspendido")]               // la excepción es Activo → Finalizado, no cualquier salida de Activo
    public async Task Un_contrato_cerrado_solo_pasa_de_Activo_a_Finalizado(string estado, string nuevoEstado)
    {
        // Precondición en una sola sentencia, sobre un contrato sin cierre: el disparador no actúa (OLD sin cierre), como el
        // Cerrar de la ranura anterior sobre un contrato que ella ve abierto.
        await using var contexto = Contexto(_propietario.Id, _administrador);
        var precondicion = estado switch
        {
            "Suspendido" => "UPDATE \"ContratosAcceso\" SET \"Estado\" = 'Suspendido', \"FechaCierreReal\" = \"FechaInicio\" + 20 WHERE \"Id\" = {0};",
            "Cancelado" => "UPDATE \"ContratosAcceso\" SET \"Estado\" = 'Cancelado', \"FechaCierreReal\" = \"FechaInicio\" + 20 WHERE \"Id\" = {0};",
            "PendienteDeConfirmar" => "UPDATE \"ContratosAcceso\" SET \"Estado\" = 'PendienteDeConfirmar', \"FechaCierreReal\" = \"FechaInicio\" + 20 WHERE \"Id\" = {0};",
            "Rechazado" => "UPDATE \"ContratosAcceso\" SET \"Estado\" = 'Rechazado', \"FechaCierreReal\" = \"FechaInicio\" + 20 WHERE \"Id\" = {0};",
            _ => "UPDATE \"ContratosAcceso\" SET \"Estado\" = 'Activo', \"FechaCierreReal\" = \"FechaInicio\" + 20 WHERE \"Id\" = {0};",
        };
        (await contexto.Database.ExecuteSqlRawAsync(precondicion, _contratoVigente)).Should().Be(1);

        var sql = nuevoEstado switch
        {
            "Finalizado" => "UPDATE \"ContratosAcceso\" SET \"Estado\" = 'Finalizado' WHERE \"Id\" = {0};",
            "Activo" => "UPDATE \"ContratosAcceso\" SET \"Estado\" = 'Activo' WHERE \"Id\" = {0};",
            _ => "UPDATE \"ContratosAcceso\" SET \"Estado\" = 'Suspendido' WHERE \"Id\" = {0};",
        };
        var cambiar = () => contexto.Database.ExecuteSqlRawAsync(sql, _contratoVigente);
        var error = (await cambiar.Should().ThrowAsync<PostgresException>()).Which;
        error.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        error.ConstraintName.Should().Be("TR_ContratosAcceso_CierreIrreversible", $"{estado} → {nuevoEstado} sobre un cerrado");

        await using var lectura = Contexto(_propietario.Id, _administrador);
        (await lectura.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente)).Estado.ToString().Should().Be(estado);
    }

    [Fact]
    public async Task Un_Cerrar_de_la_ranura_anterior_deja_Activo_en_la_columna_y_el_dominio_lo_trata_como_Finalizado()
    {
        var hoy = DiaDeNegocio.Hoy();
        await using (var contexto = Contexto(_propietario.Id, _administrador))
        {
            // El Cerrar de la versión anterior, que no conoce la columna Estado.
            (await contexto.Database.ExecuteSqlAsync(
                $"UPDATE \"ContratosAcceso\" SET \"FechaCierreReal\" = {hoy} WHERE \"Id\" = {_contratoVigente};")).Should().Be(1);
        }

        await using var lectura = Contexto(_propietario.Id, _administrador);
        var contrato = await lectura.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente);
        contrato.Estado.Should().Be(EstadoContratoAcceso.Activo, "la columna sigue en el DEFAULT");
        contrato.EstadoEfectivo.Should().Be(EstadoContratoAcceso.Finalizado);
        contrato.Invoking(c => c.Suspender()).Should().Throw<InvalidOperationException>();
        contrato.Invoking(c => c.Renovar(hoy.AddDays(40), _administrador, DateTime.UtcNow)).Should().Throw<InvalidOperationException>();
        (await lectura.ContratosAcceso.Where(ContratoAcceso.EstaVigenteEn(hoy)).AnyAsync(c => c.Id == _contratoVigente))
            .Should().BeTrue("da acceso hasta el día del cierre, como un Finalizado");
        (await lectura.ContratosAcceso.Where(ContratoAcceso.EstaVigenteEn(hoy.AddDays(1))).AnyAsync(c => c.Id == _contratoVigente))
            .Should().BeFalse("y no después");
    }

    [Theory]
    [InlineData("CK_ContratosAcceso_Estado", "UPDATE \"ContratosAcceso\" SET \"Estado\" = 'Prorrogado' WHERE \"Id\" = {0};")]
    [InlineData("CK_ContratosAcceso_Tipo", "UPDATE \"ContratosAcceso\" SET \"Tipo\" = 'Indefinido' WHERE \"Id\" = {0};")]
    [InlineData("CK_ContratosAcceso_ActivoSinDuda", "UPDATE \"ContratosAcceso\" SET \"PropiaActividad\" = 'NoLoSe' WHERE \"Id\" = {0};")]
    [InlineData("CK_ContratosAcceso_PropiaActividad", "UPDATE \"ContratosAcceso\" SET \"PropiaActividad\" = 'Quiza' WHERE \"Id\" = {0};")]
    [InlineData("CK_ContratosAcceso_NivelMaxSubcontrata", "UPDATE \"ContratosAcceso\" SET \"NivelMaxSubcontrata\" = 6 WHERE \"Id\" = {0};")]
    [InlineData("CK_ContratosAcceso_CuposNoNegativos", "UPDATE \"ContratosAcceso\" SET \"CupoTrabajadores\" = -1, \"MotivoCupo\" = 'x' WHERE \"Id\" = {0};")]
    [InlineData("CK_ContratosAcceso_MotivoSiHayCupo", "UPDATE \"ContratosAcceso\" SET \"CupoSubcontratas\" = 2 WHERE \"Id\" = {0};")]
    [InlineData("CK_ContratosAcceso_MotivoSiHayCupo", "UPDATE \"ContratosAcceso\" SET \"MotivoCupo\" = 'Sin cupo' WHERE \"Id\" = {0};")]
    [InlineData("CK_ContratosAcceso_MotivoSiHayCupo", "UPDATE \"ContratosAcceso\" SET \"CupoSubcontratas\" = 2, \"MotivoCupo\" = E' \\t ' WHERE \"Id\" = {0};")]
    [InlineData("CK_ContratosAcceso_FinalizadoConCierre", "UPDATE \"ContratosAcceso\" SET \"Estado\" = 'Finalizado' WHERE \"Id\" = {0};")]
    public async Task Un_UPDATE_por_SQL_que_rompe_una_condicion_de_B05_lo_rechaza_su_CHECK(string restriccion, string sql)
    {
        await using var contexto = Contexto(_propietario.Id, _administrador);

        // Control positivo: unas condiciones válidas con cupo y su motivo pasan.
        (await contexto.Database.ExecuteSqlAsync($"""
            UPDATE "ContratosAcceso" SET "Tipo" = 'Obra', "PropiaActividad" = 'Si', "NivelMaxSubcontrata" = 5,
                "CupoTrabajadores" = 0, "MotivoCupo" = 'Aforo' WHERE "Id" = {_contratoVigente};
            """)).Should().Be(1);
        (await contexto.Database.ExecuteSqlAsync(
            $"UPDATE \"ContratosAcceso\" SET \"CupoTrabajadores\" = NULL, \"MotivoCupo\" = NULL WHERE \"Id\" = {_contratoVigente};")).Should().Be(1);

        var romper = () => contexto.Database.ExecuteSqlRawAsync(sql, _contratoVigente);
        var error = (await romper.Should().ThrowAsync<PostgresException>()).Which;
        error.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        error.ConstraintName.Should().Be(restriccion);
    }

    // DECISION_LOG 3585: el CHECK admite hasta 5 niveles (el 6 lo rechaza la teoría de arriba).
    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    public async Task Un_nivel_de_subcontrata_de_4_o_5_se_guarda_y_se_relee(int nivel)
    {
        await using (var contexto = Contexto(_propietario.Id, _administrador))
        {
            var contrato = await contexto.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente);
            contrato.FijarCondiciones(new CondicionesContratoAcceso(null, null, nivel, null, null, null));
            await contexto.SaveChangesAsync();
        }

        await using var lectura = Contexto(_propietario.Id, _administrador);
        (await lectura.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente)).NivelMaxSubcontrata.Should().Be(nivel);
    }
    [Fact]
    public async Task El_listado_de_vigentes_excluye_en_SQL_un_contrato_suspendido()
    {
        await using (var contexto = Contexto(_propietario.Id, _administrador))
        {
            var contrato = await contexto.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente);
            contrato.Suspender();
            await contexto.SaveChangesAsync();
        }

        await using var lectura = Contexto(_propietario.Id, _administrador);
        (await lectura.ContratosAcceso.Where(ContratoAcceso.EstaVigenteEn(DiaDeNegocio.Hoy())).Select(c => c.Id).ToListAsync())
            .Should().NotContain(_contratoVigente, "EstaVigenteEn traduce el estado a SQL igual que VigenteEn");
        (await lectura.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente)).Estado.Should().Be(EstadoContratoAcceso.Suspendido);
    }

    // DECISION_LOG 2026-12-06: un Suspendido ya empezado se finaliza. Conserva la columna en Suspendido con el cierre real, que
    // la base acepta bajo runtime, no cuenta como vigente en SQL ni el día del cierre, y la base no deja pasarlo a Finalizado,
    // que le devolvería el acceso hasta el cierre (TR_ContratosAcceso_CierreIrreversible solo admite Activo → Finalizado).
    [Fact]
    public async Task Un_Suspendido_finalizado_se_guarda_bajo_runtime_sin_dar_acceso_y_la_base_no_lo_pasa_a_Finalizado()
    {
        var hoy = DiaDeNegocio.Hoy();
        await using (var contexto = Contexto(_propietario.Id, _administrador))
        {
            var contrato = await contexto.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente);
            contrato.Suspender();
            await contexto.SaveChangesAsync();
            contrato.Finalizar(hoy, hoy);
            await contexto.SaveChangesAsync();
        }

        await using var lectura = Contexto(_propietario.Id, _administrador);
        var guardado = await lectura.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente);
        guardado.Estado.Should().Be(EstadoContratoAcceso.Suspendido);
        guardado.EstadoEfectivo.Should().Be(EstadoContratoAcceso.Finalizado);
        guardado.FechaCierreReal.Should().Be(hoy);
        (await lectura.ContratosAcceso.Where(ContratoAcceso.EstaVigenteEn(hoy)).Select(c => c.Id).ToListAsync())
            .Should().NotContain(_contratoVigente, "un Suspendido finalizado no recupera el acceso, tampoco el día del cierre");

        var aFinalizado = () => lectura.Database.ExecuteSqlAsync(
            $"UPDATE \"ContratosAcceso\" SET \"Estado\" = 'Finalizado' WHERE \"Id\" = {_contratoVigente};");
        var error = (await aFinalizado.Should().ThrowAsync<PostgresException>()).Which;
        error.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        error.ConstraintName.Should().Be("TR_ContratosAcceso_CierreIrreversible");
    }

    [Fact]
    public async Task Renovar_bajo_runtime_guarda_el_historial_y_otro_Tenant_no_lo_ve_ni_lo_escribe()
    {
        var hoy = _diaDeSiembra;
        await using (var contexto = Contexto(_propietario.Id, _administrador))
        {
            var contrato = await contexto.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente);
            contrato.Renovar(hoy.AddDays(40), _administrador, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        await using (var contexto = Contexto(_propietario.Id, _administrador))
        {
            var cambio = await contexto.HistorialVigenciaContratos.IgnoreQueryFilters().SingleAsync();
            cambio.TenantId.Should().Be(_propietario.Id, "el interceptor sella el Tenant del contrato");
            cambio.ContratoAccesoId.Should().Be(_contratoVigente);
            cambio.FechaFinAnterior.Should().Be(hoy.AddDays(10));
            cambio.FechaFinNueva.Should().Be(hoy.AddDays(40));
            cambio.Origen.Should().Be(OrigenCambioVigencia.Renovacion);
            (await contexto.ContratosAcceso.Include(c => c.HistorialVigencia).SingleAsync(c => c.Id == _contratoVigente))
                .HistorialVigencia.Should().ContainSingle();
        }

        await using var ajeno = Contexto(_ajeno.Id, _administradorAjeno);
        (await ajeno.HistorialVigenciaContratos.IgnoreQueryFilters().CountAsync())
            .Should().Be(0, "RLS oculta el historial del Tenant propietario sin ayuda del filtro de EF");

        // Escritura desde el Tenant ajeno: con su propio TenantId, la FK compuesta no encuentra el contrato (que tampoco ve);
        // con el TenantId del propietario, el WITH CHECK la rechaza.
        Task<int> Insertar(Guid tenantId) => ajeno.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "HistorialVigenciaContratos" ("Id", "TenantId", "ContratoAccesoId", "FechaFinAnterior", "FechaFinNueva",
                "Origen", "RegistradoPorUsuarioId", "RegistradoEnUtc")
            VALUES ({Guid.NewGuid()}, {tenantId}, {_contratoVigente}, {hoy}, {hoy.AddDays(1)}, 'Edicion', {_administradorAjeno}, now());
            """);
        var conTenantAjeno = () => Insertar(_propietario.Id);
        (await conTenantAjeno.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, "aislamiento_tenant no deja escribir otro TenantId");
        var conSuTenant = () => Insertar(_ajeno.Id);
        (await conSuTenant.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation, "la FK (TenantId, ContratoAccesoId) no casa en el Tenant ajeno");
    }

    [Fact]
    public async Task El_historial_es_solo_de_insercion_para_el_runtime_y_de_lectura_para_soporte()
    {
        var hoy = DiaDeNegocio.Hoy();
        await using var contexto = Contexto(_propietario.Id, _administrador);
        var id = Guid.NewGuid();
        (await contexto.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "HistorialVigenciaContratos" ("Id", "TenantId", "ContratoAccesoId", "FechaFinAnterior", "FechaFinNueva",
                "Origen", "RegistradoPorUsuarioId", "RegistradoEnUtc")
            VALUES ({id}, {_propietario.Id}, {_contratoVigente}, {hoy.AddDays(10)}, {hoy.AddDays(20)}, 'Edicion', {_administrador}, now());
            """)).Should().Be(1, "control positivo: el runtime inserta en su Tenant");

        foreach (var (escribir, que) in new (Func<Task<int>>, string)[]
                 {
                     (() => contexto.Database.ExecuteSqlAsync($"UPDATE \"HistorialVigenciaContratos\" SET \"FechaFinNueva\" = {hoy} WHERE \"Id\" = {id};"), "UPDATE"),
                     (() => contexto.Database.ExecuteSqlAsync($"DELETE FROM \"HistorialVigenciaContratos\" WHERE \"Id\" = {id};"), "DELETE"),
                 })
        {
            (await escribir.Should().ThrowAsync<PostgresException>())
                .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, $"cae_app_runtime no tiene {que} sobre el historial");
        }

        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using (var catalogo = new NpgsqlCommand(
                         "SELECT relrowsecurity AND relforcerowsecurity FROM pg_class WHERE oid = 'public.\"HistorialVigenciaContratos\"'::regclass",
                         conexion))
        {
            ((bool)(await catalogo.ExecuteScalarAsync())!).Should().BeTrue("RLS activa y forzada también para el propietario");
        }

        await using var transaccion = await conexion.BeginTransactionAsync();
        var contextoFirmado = await ContextoRlsDePruebas.FirmarAsync(conexion, tenantId: _propietario.Id);
        await using (var preparar = conexion.CreateCommand())
        {
            preparar.CommandText = "SELECT set_config('app.contexto', @contexto, true); SET LOCAL ROLE cae_app_soporte;";
            preparar.Parameters.AddWithValue("contexto", contextoFirmado);
            await preparar.ExecuteNonQueryAsync();
        }
        await using (var leer = conexion.CreateCommand())
        {
            leer.CommandText = "SELECT count(*) FROM \"HistorialVigenciaContratos\";";
            ((long)(await leer.ExecuteScalarAsync())!).Should().Be(1, "Soporte lee el historial de su Tenant");
        }
        await using var escribirSoporte = conexion.CreateCommand();
        escribirSoporte.CommandText = $"DELETE FROM \"HistorialVigenciaContratos\" WHERE \"Id\" = '{id}';";
        (await FluentActions.Awaiting(() => escribirSoporte.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, "la migración solo concede SELECT a cae_app_soporte");
    }

    [Fact]
    public async Task Borrar_un_contrato_con_historial_con_la_identidad_de_la_retirada_borra_su_historial()
    {
        // La retirada de un Tenant de demostración (RetiradaTenantDemoService) corre con la identidad de bootstrap y borra
        // los contratos; la ranura anterior no conoce el historial y emite solo el DELETE del contrato, que es lo que hace
        // este test por SQL. Con la FK en RESTRICT fallaría y dejaría la retirada a medias.
        var hoy = DiaDeNegocio.Hoy();
        await using (var contexto = Contexto(_propietario.Id, _administrador))
        {
            var contrato = await contexto.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente);
            contrato.Renovar(hoy.AddDays(40), _administrador, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        await using var bootstrap = Contexto(_propietario.Id);
        (await bootstrap.Database.SqlQueryRaw<bool>(
                "SELECT (rolsuper OR rolbypassrls) AS \"Value\" FROM pg_roles WHERE rolname = current_user").SingleAsync())
            .Should().BeTrue("la retirada usa la identidad de bootstrap, que salta RLS");
        (await bootstrap.Database.SqlQueryRaw<string>(
                "SELECT confdeltype::text AS \"Value\" FROM pg_constraint WHERE conname = 'FK_HistorialVigenciaContratos_ContratosAcceso_TenantId_Contrat~'")
            .SingleAsync()).Should().Be("c", "la FK del historial hacia el contrato es ON DELETE CASCADE");
        (await bootstrap.HistorialVigenciaContratos.IgnoreQueryFilters().CountAsync(h => h.ContratoAccesoId == _contratoVigente))
            .Should().Be(1, "control positivo: el contrato tiene historial antes de borrarlo");

        (await bootstrap.Database.ExecuteSqlAsync($"DELETE FROM \"ContratosAcceso\" WHERE \"Id\" = {_contratoVigente};"))
            .Should().Be(1, "el borrado del contrato no lo bloquea su historial");

        (await bootstrap.HistorialVigenciaContratos.IgnoreQueryFilters().CountAsync(h => h.ContratoAccesoId == _contratoVigente))
            .Should().Be(0, "el historial se va con su contrato");
        (await bootstrap.ContratosAcceso.IgnoreQueryFilters().CountAsync(c => c.Id == _contratoCaducado))
            .Should().Be(1, "solo se borra el contrato pedido");
    }

    [Fact]
    public async Task Participaciones_el_alta_bajo_runtime_guarda_la_primera_y_otro_Tenant_no_la_ve()
    {
        var hoy = DiaDeNegocio.Hoy();
        Guid nuevo;
        await using (var contexto = Contexto(_propietario.Id, _administrador))
        {
            var contrato = ContratoAcceso.Crear(_cliente, _centro, _segundaContratista, hoy, null, null);
            contexto.ContratosAcceso.Add(contrato);
            await contexto.SaveChangesAsync();
            nuevo = contrato.Id;
        }

        await using var lectura = Contexto(_propietario.Id, _administrador);
        var participacion = await lectura.ParticipacionesContratoAcceso.IgnoreQueryFilters().SingleAsync(p => p.ContratoAccesoId == nuevo);
        participacion.Should().Match<ParticipacionContratoAcceso>(p => p.TenantId == _propietario.Id && p.ClienteEmpresarialId == _cliente
            && p.EmpresaContratistaId == _segundaContratista && p.Estado == EstadoParticipacionContrato.Activa && p.FechaAlta == hoy);
        (await lectura.ParticipacionesContratoAcceso.IgnoreQueryFilters().Select(p => p.ContratoAccesoId).ToListAsync())
            .Should().BeEquivalentTo([_contratoVigente, _contratoCaducado, nuevo], "control positivo: una por contrato del propio Tenant");

        await using var ajeno = Contexto(_ajeno.Id, _administradorAjeno);
        (await ajeno.ParticipacionesContratoAcceso.IgnoreQueryFilters().Select(p => p.ContratoAccesoId).ToListAsync())
            .Should().Equal([_contratoAjeno], "RLS oculta las participaciones del Tenant ajeno aunque se quite el filtro de EF");
    }

    [Fact]
    public async Task Participaciones_anadir_y_retirar_con_el_dominio_se_guardan_bajo_runtime()
    {
        var hoy = DiaDeNegocio.Hoy();
        await using (var contexto = Contexto(_propietario.Id, _administrador))
        {
            var contrato = await contexto.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contratoVigente);
            contrato.AnadirParticipacion(_segundaContratista, hoy);
            await contexto.SaveChangesAsync();
        }
        await using (var contexto = Contexto(_propietario.Id, _administrador))
        {
            var contrato = await contexto.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contratoVigente);
            contrato.Participaciones.Should().HaveCount(2);
            contrato.RetirarParticipacion(_contratista, hoy, _administrador, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        await using var lectura = Contexto(_propietario.Id, _administrador);
        var filas = await lectura.ParticipacionesContratoAcceso.Where(p => p.ContratoAccesoId == _contratoVigente).ToListAsync();
        filas.Single(p => p.EmpresaContratistaId == _contratista).Should().Match<ParticipacionContratoAcceso>(p =>
            p.Estado == EstadoParticipacionContrato.Retirada && p.FechaRetirada == hoy && p.RetiradaPorUsuarioId == _administrador);
        filas.Single(p => p.EmpresaContratistaId == _segundaContratista).EstaActiva.Should().BeTrue();
        (await lectura.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente)).EmpresaContratistaId
            .Should().Be(_contratista, "la columna de compatibilidad no cambia al retirar la primera participación");
    }

    [Fact]
    public async Task Participaciones_anular_bajo_runtime_no_cuenta_dias_y_deja_volver_a_la_misma_Empresa()
    {
        var hoy = DiaDeNegocio.Hoy();
        await using (var contexto = Contexto(_propietario.Id, _administrador))
        {
            var contrato = await contexto.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contratoVigente);
            contrato.AnadirParticipacion(_segundaContratista, hoy.AddDays(3));
            await contexto.SaveChangesAsync();
        }
        await using (var contexto = Contexto(_propietario.Id, _administrador))
        {
            var contrato = await contexto.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contratoVigente);
            contrato.AnularParticipacion(_segundaContratista, _administrador, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }
        await using (var contexto = Contexto(_propietario.Id, _administrador))
        {
            // El índice único solo cuenta las activas: la Anulada no impide volver a darla de alta.
            var contrato = await contexto.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contratoVigente);
            contrato.AnadirParticipacion(_segundaContratista, hoy.AddDays(1), TratamientoRequisitosReingreso.Conservar, _administrador, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        await using var lectura = Contexto(_propietario.Id, _administrador);
        var suyas = await lectura.ParticipacionesContratoAcceso
            .Where(p => p.ContratoAccesoId == _contratoVigente && p.EmpresaContratistaId == _segundaContratista).ToListAsync();
        suyas.Should().ContainSingle(p => p.Estado == EstadoParticipacionContrato.Anulada && p.FechaRetirada == null
            && p.RetiradaPorUsuarioId == _administrador && p.RetiradaEnUtc != null);
        suyas.Should().ContainSingle(p => p.EstaActiva && p.FechaAlta == hoy.AddDays(1));
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task Participaciones_la_base_rechaza_un_reingreso_incompleto(bool eleccion, bool autor, bool instante)
    {
        await using var contexto = Contexto(_propietario.Id, _administrador);
        var contrato = await contexto.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contratoVigente);
        var nueva = contrato.AnadirParticipacion(_segundaContratista, DiaDeNegocio.Hoy());
        var fila = contexto.Entry(nueva);
        if (eleccion)
            fila.Property(p => p.TratamientoReingreso).CurrentValue = TratamientoRequisitosReingreso.Conservar;
        if (autor)
            fila.Property(p => p.ReingresoPorUsuarioId).CurrentValue = _administrador;
        if (instante)
            fila.Property(p => p.ReingresoEnUtc).CurrentValue = DateTime.UtcNow;

        var guardar = () => contexto.SaveChangesAsync();
        var error = (await guardar.Should().ThrowAsync<DbUpdateException>()).Which;
        error.InnerException.Should().BeOfType<PostgresException>().Which.ConstraintName.Should()
            .Be("CK_ParticipacionesContratoAcceso_ReingresoCoherente");
    }

    [Theory]
    [InlineData(TratamientoRequisitosReingreso.Conservar, null, 0)]
    [InlineData(TratamientoRequisitosReingreso.Conservar, TratamientoRequisitosReingreso.Rechazar, null)]
    [InlineData(TratamientoRequisitosReingreso.Conservar, TratamientoRequisitosReingreso.Conservar, -1)]
    [InlineData(null, TratamientoRequisitosReingreso.Limpiar, -1)]
    [InlineData(TratamientoRequisitosReingreso.Rechazar, null, null)]
    [InlineData(TratamientoRequisitosReingreso.Limpiar, null, null)]
    [InlineData(TratamientoRequisitosReingreso.Rechazar, TratamientoRequisitosReingreso.Limpiar, 0)]
    [InlineData(TratamientoRequisitosReingreso.Limpiar, TratamientoRequisitosReingreso.Rechazar, 0)]
    [InlineData(TratamientoRequisitosReingreso.Rechazar, TratamientoRequisitosReingreso.Rechazar, -1)]
    [InlineData(TratamientoRequisitosReingreso.Limpiar, TratamientoRequisitosReingreso.Limpiar, 1)]
    public async Task Participaciones_la_base_rechaza_un_corte_incoherente(
        TratamientoRequisitosReingreso? eleccion, TratamientoRequisitosReingreso? tratamientoCorte, int? desfaseSegundos)
    {
        await using var contexto = Contexto(_propietario.Id, _administrador);
        var contrato = await contexto.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contratoVigente);
        var nueva = contrato.AnadirParticipacion(_segundaContratista, DiaDeNegocio.Hoy());
        var fila = contexto.Entry(nueva);
        var ahora = DateTime.UtcNow;
        if (eleccion.HasValue)
        {
            fila.Property(p => p.TratamientoReingreso).CurrentValue = eleccion;
            fila.Property(p => p.ReingresoPorUsuarioId).CurrentValue = _administrador;
            fila.Property(p => p.ReingresoEnUtc).CurrentValue = ahora;
        }
        fila.Property(p => p.TratamientoCorte).CurrentValue = tratamientoCorte;
        if (desfaseSegundos.HasValue)
            fila.Property(p => p.CorteRequisitosEnUtc).CurrentValue = ahora.AddSeconds(desfaseSegundos.Value);

        var guardar = () => contexto.SaveChangesAsync();
        var error = (await guardar.Should().ThrowAsync<DbUpdateException>()).Which;
        error.InnerException.Should().BeOfType<PostgresException>().Which.ConstraintName.Should()
            .Be("CK_ParticipacionesContratoAcceso_CorteCoherente");
    }

    [Fact]
    public async Task Participaciones_la_base_admite_una_sola_sin_retirar_por_Empresa_y_contrato()
    {
        await using var contexto = Contexto(_propietario.Id, _administrador);

        var duplicada = () => InsertarParticipacionAsync(contexto, _propietario.Id, _cliente, _contratista);
        (await duplicada.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation, "la Empresa contratista ya tiene una participación activa");

        (await contexto.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "ParticipacionesContratoAcceso"
               SET "Estado" = 'Retirada', "FechaRetirada" = "FechaAlta", "RetiradaPorUsuarioId" = {_administrador}, "RetiradaEnUtc" = now()
             WHERE "ContratoAccesoId" = {_contratoVigente};
            """)).Should().Be(1, "el runtime puede retirar: tiene UPDATE de las columnas de la retirada");

        (await InsertarParticipacionAsync(contexto, _propietario.Id, _cliente, _contratista))
            .Should().Be(1, "retirada la anterior, la misma Empresa contratista puede volver con otra participación");
    }

    [Fact]
    public async Task Participaciones_la_base_rechaza_al_Cliente_empresarial_como_contratista_y_otro_Tenant()
    {
        await using var contexto = Contexto(_propietario.Id, _administrador);

        var clienteComoContratista = () => InsertarParticipacionAsync(contexto, _propietario.Id, _cliente, _cliente);
        (await clienteComoContratista.Should().ThrowAsync<PostgresException>())
            .Which.ConstraintName.Should().Be("CK_ParticipacionesContratoAcceso_ContratistaDistintaDelCliente");

        // Una Anulada registra quién y cuándo, como una Retirada; sin ellos, el CHECK la rechaza. Sobre una participación que
        // aún no ha empezado, para que no la pare antes el disparador de la salida.
        (await InsertarParticipacionAsync(contexto, _propietario.Id, _cliente, _segundaContratista, DiaDeNegocio.Hoy().AddDays(3)))
            .Should().Be(1);
        var anuladaSinQuien = () => contexto.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE \"ParticipacionesContratoAcceso\" SET \"Estado\" = 'Anulada' WHERE \"EmpresaContratistaId\" = {_segundaContratista};");
        (await anuladaSinQuien.Should().ThrowAsync<PostgresException>())
            .Which.ConstraintName.Should().Be("CK_ParticipacionesContratoAcceso_RetiradaCoherente");

        // Copiar otro Cliente empresarial para esquivar el CHECK no pasa: la FK compuesta exige el del contrato.
        var otroCliente = () => InsertarParticipacionAsync(contexto, _propietario.Id, _otroCliente, _cliente);
        (await otroCliente.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);

        var tenantAjeno = () => InsertarParticipacionAsync(contexto, _ajeno.Id, _cliente, _segundaContratista);
        (await tenantAjeno.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, "el WITH CHECK rechaza el TenantId ajeno");

        // Desde el Tenant ajeno, con su propio TenantId y su Empresa contratista, el WITH CHECK pasa: lo que impide colgarse
        // del contrato del propietario es la FK compuesta, que busca el contrato en el Tenant de la fila.
        await using var ajeno = Contexto(_ajeno.Id, _administradorAjeno);
        var colgarseDeOtroTenant = () => InsertarParticipacionAsync(ajeno, _ajeno.Id, _cliente, _contratistaAjena);
        (await colgarseDeOtroTenant.Should().ThrowAsync<PostgresException>())
            .Which.ConstraintName.Should().Be("FK_ParticipacionesContratoAcceso_ContratosAcceso_TenantId_Cont~");
    }

    /// <summary>
    /// Hallazgo MEDIA de Gemini sobre la parte 1 de IN-44: con el UPDATE de las columnas de la salida, el runtime podía, por
    /// SQL directo, devolver una salida a Activa o pasar a Anulada una participación ya empezada o una Retirada, y borrar su
    /// historial de presencia. Lo rechaza TR_ParticipacionesContratoAcceso_SalidaIrreversible.
    /// </summary>
    [Fact]
    public async Task Participaciones_la_salida_es_irreversible_y_solo_se_anula_antes_del_alta_bajo_runtime()
    {
        const string disparador = "TR_ParticipacionesContratoAcceso_SalidaIrreversible";
        var hoy = DiaDeNegocio.Hoy();
        await using var contexto = Contexto(_propietario.Id, _administrador);
        (await InsertarParticipacionAsync(contexto, _propietario.Id, _cliente, _segundaContratista, hoy.AddDays(3))).Should().Be(1);
        (await InsertarParticipacionAsync(contexto, _propietario.Id, _cliente, _otroCliente, hoy)).Should().Be(1);

        // Solo literales del propio test: el SET es parte de lo que se prueba y no admite parámetros.
        Task<int> Escribir(Guid contratista, string set)
        {
            var sql = $"UPDATE \"ParticipacionesContratoAcceso\" SET {set} WHERE \"ContratoAccesoId\" = '{_contratoVigente}' AND \"EmpresaContratistaId\" = '{contratista}';";
            return contexto.Database.ExecuteSqlRawAsync(sql);
        }
        var anular = $"\"Estado\" = 'Anulada', \"RetiradaPorUsuarioId\" = '{_administrador}', \"RetiradaEnUtc\" = now()";
        async Task RechazaAsync(Guid contratista, string set, string porque)
        {
            var escribir = () => Escribir(contratista, set);
            (await escribir.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be(disparador, porque);
        }

        // Anular solo antes del alta: ni la que empezó hace días ni la que empieza hoy.
        await RechazaAsync(_contratista, anular, "una participación ya empezada se retira, no se anula");
        await RechazaAsync(_otroCliente, anular, "el día de alta ya cuenta como empezada");
        (await Escribir(_segundaContratista, anular)).Should().Be(1, "la futura sí se anula");

        // La Anulada es terminal: ni vuelve a Activa ni pasa a Retirada.
        await RechazaAsync(_segundaContratista, "\"Estado\" = 'Activa', \"RetiradaPorUsuarioId\" = NULL, \"RetiradaEnUtc\" = NULL",
            "una Anulada no vuelve a Activa");
        await RechazaAsync(_segundaContratista, $"\"Estado\" = 'Retirada', \"FechaRetirada\" = '{hoy.AddDays(3):yyyy-MM-dd}'",
            "una Anulada no pasa a Retirada");

        // La Retirada también: ni se anula (perdería su fecha de retirada), ni cambia su salida, ni vuelve a Activa.
        (await Escribir(_contratista,
                $"\"Estado\" = 'Retirada', \"FechaRetirada\" = '{hoy:yyyy-MM-dd}', \"RetiradaPorUsuarioId\" = '{_administrador}', \"RetiradaEnUtc\" = now()"))
            .Should().Be(1, "Activa → Retirada es la salida normal");
        await RechazaAsync(_contratista, "\"Estado\" = 'Anulada', \"FechaRetirada\" = NULL", "anular una Retirada borraría su historial de presencia");
        await RechazaAsync(_contratista, "\"FechaRetirada\" = \"FechaRetirada\" - 1", "la fecha de una retirada ya escrita no cambia");
        await RechazaAsync(_contratista, $"\"RetiradaPorUsuarioId\" = '{Guid.NewGuid()}'", "ni quién la retiró");
        await RechazaAsync(_contratista, "\"RetiradaEnUtc\" = now() - interval '1 day'", "ni cuándo");
        await RechazaAsync(_contratista, "\"Estado\" = 'Activa', \"FechaRetirada\" = NULL, \"RetiradaPorUsuarioId\" = NULL, \"RetiradaEnUtc\" = NULL",
            "una Retirada no vuelve a Activa");
        (await Escribir(_contratista, $"\"Version\" = '{Guid.NewGuid()}'"))
            .Should().Be(1, "la concurrencia optimista sigue pudiendo renovar la Version de una salida");

        (await contexto.Database.SqlQueryRaw<string>("""
                SELECT p.prosecdef::text || '|' || array_to_string(p.proconfig, ';') AS "Value"
                  FROM pg_proc p
                 WHERE p.proname = 'participacion_contrato_acceso_salida_irreversible' AND p.pronamespace = 'public'::regnamespace
                """).SingleAsync())
            .Should().Be("false|search_path=pg_catalog, pg_temp", "como TR_ContratosAcceso_CierreIrreversible: sin SECURITY DEFINER y con search_path fijo");
    }

    [Fact]
    public async Task Participaciones_el_runtime_no_borra_ni_cambia_las_coordenadas_y_soporte_solo_lee()
    {
        await using var contexto = Contexto(_propietario.Id, _administrador);
        foreach (var (sql, que) in new[]
                 {
                     ("DELETE FROM \"ParticipacionesContratoAcceso\";", "DELETE"),
                     ($"UPDATE \"ParticipacionesContratoAcceso\" SET \"EmpresaContratistaId\" = '{_segundaContratista}';", "UPDATE de la Empresa"),
                     ("UPDATE \"ParticipacionesContratoAcceso\" SET \"FechaAlta\" = \"FechaAlta\" - 1;", "UPDATE del alta"),
                     ("UPDATE \"ParticipacionesContratoAcceso\" SET \"EstaEliminado\" = true;", "UPDATE de la baja lógica"),
                 })
        {
            var escribir = () => contexto.Database.ExecuteSqlRawAsync(sql);
            (await escribir.Should().ThrowAsync<PostgresException>())
                .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, $"cae_app_runtime no tiene {que}");
        }

        // El conjunto exacto, por tabla y por columna, de todo rol salvo el propietario, PUBLIC incluido (grantee 0, que no
        // está en pg_roles): cualquier permiso de más (UPDATE de ContratoAccesoId, algo para aprovisionamiento o para
        // PUBLIC, DELETE para soporte, un WITH GRANT OPTION) cambia esta lista.
        (await contexto.Database.SqlQueryRaw<string>("""
                SELECT COALESCE(r.rolname, 'PUBLIC') || ':' || a.privilege_type
                       || CASE WHEN a.is_grantable THEN ':GRANT' ELSE '' END AS "Value"
                  FROM pg_class c CROSS JOIN LATERAL aclexplode(c.relacl) a LEFT JOIN pg_roles r ON r.oid = a.grantee
                 WHERE c.oid = 'public."ParticipacionesContratoAcceso"'::regclass AND a.grantee <> c.relowner
                UNION ALL
                SELECT COALESCE(r.rolname, 'PUBLIC') || ':' || a.privilege_type || ':' || att.attname
                       || CASE WHEN a.is_grantable THEN ':GRANT' ELSE '' END
                  FROM pg_attribute att JOIN pg_class c ON c.oid = att.attrelid
                       CROSS JOIN LATERAL aclexplode(att.attacl) a LEFT JOIN pg_roles r ON r.oid = a.grantee
                 WHERE att.attrelid = 'public."ParticipacionesContratoAcceso"'::regclass AND a.grantee <> c.relowner
                """).ToListAsync()).Should().BeEquivalentTo(
            "cae_app_runtime:SELECT", "cae_app_runtime:INSERT", "cae_app_soporte:SELECT",
            "cae_app_runtime:UPDATE:Estado", "cae_app_runtime:UPDATE:FechaRetirada", "cae_app_runtime:UPDATE:RetiradaPorUsuarioId",
            "cae_app_runtime:UPDATE:RetiradaEnUtc", "cae_app_runtime:UPDATE:Version", "cae_app_runtime:UPDATE:TenantContratistaId");

        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using (var catalogo = new NpgsqlCommand(
                         "SELECT relrowsecurity AND relforcerowsecurity FROM pg_class WHERE oid = 'public.\"ParticipacionesContratoAcceso\"'::regclass",
                         conexion))
        {
            ((bool)(await catalogo.ExecuteScalarAsync())!).Should().BeTrue("RLS activa y forzada también para el propietario");
        }

        await using var transaccion = await conexion.BeginTransactionAsync();
        var contextoFirmado = await ContextoRlsDePruebas.FirmarAsync(conexion, tenantId: _propietario.Id);
        await using (var preparar = conexion.CreateCommand())
        {
            preparar.CommandText = "SELECT set_config('app.contexto', @contexto, true); SET LOCAL ROLE cae_app_soporte;";
            preparar.Parameters.AddWithValue("contexto", contextoFirmado);
            await preparar.ExecuteNonQueryAsync();
        }
        await using (var leer = conexion.CreateCommand())
        {
            leer.CommandText = "SELECT count(*) FROM \"ParticipacionesContratoAcceso\";";
            ((long)(await leer.ExecuteScalarAsync())!).Should().Be(2, "Soporte lee las participaciones de su Tenant, y solo esas");
        }
        await using var escribirSoporte = conexion.CreateCommand();
        escribirSoporte.CommandText = "UPDATE \"ParticipacionesContratoAcceso\" SET \"Estado\" = 'Retirada';";
        (await FluentActions.Awaiting(() => escribirSoporte.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, "la migración solo concede SELECT a cae_app_soporte");
    }

    /// <summary>
    /// IN-44, parte 2b1 (D1): el vínculo con el Tenant TEC vive también en la participación. Mientras exista la columna del
    /// contrato, la base lo copia solo a las participaciones de la Empresa contratista del contrato, al vincular y al dar de
    /// alta; el vínculo de una participación se escribe una sola vez; y ni un UPDATE ni un INSERT directos del runtime
    /// escriben otro valor que el del contrato (hallazgo MEDIA del revisor-puente: sin esto, contrato y participación podían
    /// nombrar Tenants distintos para la misma Empresa contratista).
    /// </summary>
    [Fact]
    public async Task Participaciones_el_Tenant_TEC_sigue_al_contrato_solo_en_las_de_su_Empresa_y_se_escribe_una_sola_vez_bajo_runtime()
    {
        var hoy = DiaDeNegocio.Hoy();
        var tec = Guid.NewGuid();
        var otroTec = Guid.NewGuid();
        await using var contexto = Contexto(_propietario.Id, _administrador);
        (await InsertarParticipacionAsync(contexto, _propietario.Id, _cliente, _segundaContratista)).Should().Be(1);

        // Solo literales del propio test.
        Task<int> Ejecutar(string sql) => contexto.Database.ExecuteSqlRawAsync(sql);
        Task<int> VincularContrato(Guid contrato, Guid tenant) =>
            Ejecutar($"UPDATE \"ContratosAcceso\" SET \"TenantContratistaId\" = '{tenant}' WHERE \"Id\" = '{contrato}';");
        Task<int> VincularParticipacion(Guid contrato, Guid contratista, string valor) =>
            Ejecutar($"UPDATE \"ParticipacionesContratoAcceso\" SET \"TenantContratistaId\" = {valor} WHERE \"ContratoAccesoId\" = '{contrato}' AND \"EmpresaContratistaId\" = '{contratista}';");
        Task<List<string>> VinculosAsync(Guid contrato) => contexto.Database.SqlQuery<string>($"""
            SELECT p."EmpresaContratistaId"::text || '|' || COALESCE(p."TenantContratistaId"::text, 'sin vincular') AS "Value"
              FROM "ParticipacionesContratoAcceso" p WHERE p."ContratoAccesoId" = {contrato}
            """).ToListAsync();
        async Task RechazaAsync(Func<Task<int>> escribir, string restriccion, string porque) =>
            (await escribir.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be(restriccion, porque);

        Task<int> InsertarVinculada(Guid contratista, Guid tenant) => contexto.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ParticipacionesContratoAcceso" ("Id", "TenantId", "ContratoAccesoId", "ClienteEmpresarialId",
                "EmpresaContratistaId", "Estado", "FechaAlta", "TenantContratistaId", "Version", "CreadoEnUtc", "EstaEliminado")
            VALUES ({Guid.NewGuid()}, {_propietario.Id}, {_contratoVigente}, {_cliente}, {contratista}, 'Activa', {hoy.AddDays(1)},
                {tenant}, {Guid.NewGuid()}, now(), false);
            """);
        const string delContrato = "TR_ParticipacionesContratoAcceso_TenantContratistaDelContrato";

        await RechazaAsync(() => VincularParticipacion(_contratoVigente, _contratista, $"'{tec}'"), delContrato,
            "la participación no se vincula antes que su contrato");

        (await VincularContrato(_contratoVigente, tec)).Should().Be(1);
        (await VinculosAsync(_contratoVigente)).Should().BeEquivalentTo(
            [$"{_contratista}|{tec}", $"{_segundaContratista}|sin vincular"],
            "vincular el contrato solo vincula las participaciones de su Empresa contratista");

        const string unaVez = "TR_ParticipacionesContratoAcceso_TenantContratistaUnaVez";
        await RechazaAsync(() => VincularParticipacion(_contratoVigente, _contratista, $"'{otroTec}'"), unaVez, "el vínculo no cambia");
        await RechazaAsync(() => VincularParticipacion(_contratoVigente, _contratista, "NULL"), unaVez, "ni se vacía");
        (await VincularParticipacion(_contratoVigente, _contratista, $"'{tec}'")).Should().Be(1, "reescribir el mismo valor no es un cambio");
        await RechazaAsync(() => VincularParticipacion(_contratoVigente, _segundaContratista, $"'{otroTec}'"), delContrato,
            "la participación de otra Empresa contratista todavía no admite vínculo");

        // Una participación nueva de la Empresa contratista del contrato nace vinculada; la de otra Empresa, no.
        (await Ejecutar($"""
            UPDATE "ParticipacionesContratoAcceso"
               SET "Estado" = 'Retirada', "FechaRetirada" = '{hoy:yyyy-MM-dd}', "RetiradaPorUsuarioId" = '{_administrador}', "RetiradaEnUtc" = now()
             WHERE "ContratoAccesoId" = '{_contratoVigente}' AND "EmpresaContratistaId" = '{_contratista}';
            """)).Should().Be(1);
        await RechazaAsync(() => InsertarVinculada(_contratista, otroTec), delContrato,
            "un INSERT con otro Tenant no desvía la participación de la Empresa contratista del contrato");
        await RechazaAsync(() => InsertarVinculada(_otroCliente, otroTec), delContrato,
            "ni vincula por su cuenta la de otra Empresa contratista");
        (await InsertarParticipacionAsync(contexto, _propietario.Id, _cliente, _contratista, hoy.AddDays(1))).Should().Be(1);
        (await InsertarParticipacionAsync(contexto, _propietario.Id, _cliente, _otroCliente)).Should().Be(1);
        (await VinculosAsync(_contratoVigente)).Should().BeEquivalentTo(
            [$"{_contratista}|{tec}", $"{_contratista}|{tec}", $"{_segundaContratista}|sin vincular", $"{_otroCliente}|sin vincular"]);

        // Un contrato que se guarda ya vinculado, con su primera participación en el mismo SaveChanges (así siembra la demo):
        // EF inserta el contrato antes que la participación, y esta nace con el Tenant TEC del contrato.
        var yaVinculado = ContratoAcceso.Crear(_cliente, _centro, _contratista, hoy, null, null);
        yaVinculado.VincularTenantContratista(tec);
        contexto.ContratosAcceso.Add(yaVinculado);
        await contexto.SaveChangesAsync();
        (await VinculosAsync(yaVinculado.Id)).Should().Equal($"{_contratista}|{tec}");

        // IN-44, parte 2c1: un contrato cargado con sus participaciones, como queda en el contexto del circuito, y vinculado
        // después. El dominio refleja el Tenant TEC en la participación rastreada, EF no envía esa columna en la
        // actualización (PropertySaveBehavior.Ignore) y la fila la escribe el disparador del contrato. Si EF la enviara y su
        // orden llegara antes que la del contrato, el disparador de la participación la rechazaría.
        var sinVincular = ContratoAcceso.Crear(_cliente, _centro, _contratista, hoy, null, null);
        contexto.ContratosAcceso.Add(sinVincular);
        await contexto.SaveChangesAsync();
        (await VinculosAsync(sinVincular.Id)).Should().Equal($"{_contratista}|sin vincular");
        contexto.ChangeTracker.Clear();
        var cargado = await contexto.ContratosAcceso.AsTracking().Include(c => c.Participaciones).SingleAsync(c => c.Id == sinVincular.Id);
        cargado.VincularTenantContratista(tec);
        cargado.Participaciones.Should().ContainSingle().Which.TenantContratistaId.Should().Be(tec, "el agregado en memoria dice lo mismo que dirá la fila");
        await contexto.SaveChangesAsync();
        (await VinculosAsync(sinVincular.Id)).Should().Equal($"{_contratista}|{tec}");

        (await contexto.Database.SqlQueryRaw<string>("""
                SELECT p.proname || '|' || p.prosecdef::text || '|' || array_to_string(p.proconfig, ';') AS "Value"
                  FROM pg_proc p
                 WHERE p.pronamespace = 'public'::regnamespace
                   AND p.proname IN ('participacion_contrato_acceso_tenant_contratista', 'contrato_acceso_copia_tenant_contratista')
                """).ToListAsync())
            .Should().BeEquivalentTo(
                [
                    "participacion_contrato_acceso_tenant_contratista|false|search_path=pg_catalog, pg_temp",
                    "contrato_acceso_copia_tenant_contratista|false|search_path=pg_catalog, pg_temp",
                ],
                "sin SECURITY DEFINER y con search_path fijo: escriben con los permisos y la RLS de quien ejecuta");

        // Otro Tenant no ve ni vincula las participaciones del Tenant propietario.
        await using var ajeno = Contexto(_ajeno.Id, _administradorAjeno);
        (await ajeno.Database.ExecuteSqlAsync(
                $"UPDATE \"ParticipacionesContratoAcceso\" SET \"TenantContratistaId\" = {otroTec} WHERE \"ContratoAccesoId\" = {_contratoVigente};"))
            .Should().Be(0, "la RLS oculta las participaciones de otro Tenant");
    }

    [Fact]
    public async Task Participaciones_borrar_el_contrato_con_la_identidad_de_la_retirada_las_borra()
    {
        await using var bootstrap = Contexto(_propietario.Id);
        (await bootstrap.Database.SqlQueryRaw<bool>(
                "SELECT (rolsuper OR rolbypassrls) AS \"Value\" FROM pg_roles WHERE rolname = current_user").SingleAsync())
            .Should().BeTrue("la retirada usa la identidad de bootstrap, que salta RLS");
        (await bootstrap.Database.SqlQueryRaw<string>(
                "SELECT confdeltype::text AS \"Value\" FROM pg_constraint WHERE conname = 'FK_ParticipacionesContratoAcceso_ContratosAcceso_TenantId_Cont~'")
            .SingleAsync()).Should().Be("c", "la FK de la participación hacia el contrato es ON DELETE CASCADE");

        (await bootstrap.Database.ExecuteSqlAsync($"DELETE FROM \"ContratosAcceso\" WHERE \"Id\" = {_contratoVigente};"))
            .Should().Be(1, "la participación no bloquea el borrado de su contrato");

        (await bootstrap.ParticipacionesContratoAcceso.IgnoreQueryFilters().Select(p => p.ContratoAccesoId).ToListAsync())
            .Should().BeEquivalentTo([_contratoCaducado, _contratoAjeno], "solo se van las del contrato borrado");
    }

    private Task<int> InsertarParticipacionAsync(
        CaeManagerDbContext contexto, Guid tenant, Guid cliente, Guid contratista, DateOnly? fechaAlta = null) =>
        contexto.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ParticipacionesContratoAcceso" ("Id", "TenantId", "ContratoAccesoId", "ClienteEmpresarialId",
                "EmpresaContratistaId", "Estado", "FechaAlta", "Version", "CreadoEnUtc", "EstaEliminado")
            VALUES ({Guid.NewGuid()}, {tenant}, {_contratoVigente}, {cliente}, {contratista}, 'Activa', {fechaAlta ?? DiaDeNegocio.Hoy()},
                {Guid.NewGuid()}, now(), false);
            """);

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
            NombreCompleto = "Administrador",
            EmailConfirmed = true,
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString()
        });
        contexto.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = rolId });
    }

    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null, IInterceptor? interceptorDeGuardado = null,
        IActorAuditoria? actorAuditoria = null)
    {
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            usuario is null ? _cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"));
        if (actorAuditoria is not null)
            opciones.AddInterceptors(new CaeManager.Infrastructure.Auditing.AuditoriaInterceptor(actorAuditoria));
        opciones.AddInterceptors(new TenantSelladoInterceptor(tenant));
        if (usuario is not null)
            opciones.AddInterceptors(new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(),
                new CurrentUserServiceFalso(usuario.Value, Roles.Administrador, tenantOrigenId: tenantId), BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new ConcurrenciaOptimistaInterceptor());
        if (interceptorDeGuardado is not null)
            opciones.AddInterceptors(interceptorDeGuardado);
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
