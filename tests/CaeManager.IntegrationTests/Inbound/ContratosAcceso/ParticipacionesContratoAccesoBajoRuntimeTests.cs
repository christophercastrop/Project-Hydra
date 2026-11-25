using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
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
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

/// <summary>
/// IN-44, parte 1: las participaciones de las Empresas contratistas en un contrato de acceso, bajo <c>cae_app_runtime</c>
/// con contexto firmado. El alta guarda la primera participación, RLS aísla por Tenant sin ayuda del filtro de EF, el
/// índice único admite una sola participación sin retirar por Empresa y contrato, la FK compuesta y el CHECK impiden que la
/// contratista sea el Cliente empresarial, y el runtime solo puede actualizar las columnas de la retirada.
/// </summary>
public class ParticipacionesContratoAccesoBajoRuntimeTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _propietario = new("Tenant propietario del Cliente empresarial");
    private readonly Tenant _ajeno = new("Tenant propietario ajeno");
    private readonly Guid _administrador = Guid.NewGuid();
    private readonly Guid _administradorAjeno = Guid.NewGuid();
    private Guid _cliente;
    private Guid _otroCliente;
    private Guid _contratista;
    private Guid _segundaContratista;
    private Guid _contrato;
    private Guid _contratoAjeno;

    public async Task InitializeAsync()
    {
        var hoy = DiaDeNegocio.Hoy();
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
            var segunda = new Empresa("Segunda Empresa contratista", "B10380210");
            contexto.Empresas.AddRange(cliente, otroCliente, contratista, segunda);
            contexto.Centros.Add(new Centro(cliente.Id, cliente.Id, "Centro de trabajo del titular"));
            await contexto.SaveChangesAsync();
            _cliente = cliente.Id; _otroCliente = otroCliente.Id; _contratista = contratista.Id; _segundaContratista = segunda.Id;
        }

        // El alta va por el runtime: es la escritura real del comando de alta, con el INSERT de la participación incluido.
        await using (var contexto = Contexto(_propietario.Id, _administrador))
        {
            var centro = await contexto.Centros.SingleAsync();
            var contrato = ContratoAcceso.Crear(_cliente, centro.Id, _contratista, hoy.AddDays(-10), hoy.AddDays(30), null);
            contexto.ContratosAcceso.Add(contrato);
            await contexto.SaveChangesAsync();
            _contrato = contrato.Id;
        }

        await using (var contexto = Contexto(_ajeno.Id))
        {
            var cliente = Empresa.CrearComoCliente("Cliente empresarial ajeno", "B10380186", false, null, null);
            var contratista = new Empresa("Empresa contratista ajena", "B10380194");
            contexto.Empresas.AddRange(cliente, contratista);
            var centro = new Centro(cliente.Id, cliente.Id, "Centro de trabajo ajeno");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();
            var ajeno = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, hoy.AddDays(-10), null, null);
            contexto.ContratosAcceso.Add(ajeno);
            await contexto.SaveChangesAsync();
            _contratoAjeno = ajeno.Id;
        }
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task El_alta_bajo_runtime_guarda_la_primera_participacion_y_otro_Tenant_no_la_ve()
    {
        await using var contexto = Contexto(_propietario.Id, _administrador);
        (await contexto.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");

        var propias = await contexto.ParticipacionesContratoAcceso.IgnoreQueryFilters().ToListAsync();
        var participacion = propias.Should().ContainSingle("control positivo: el Tenant ve la participación de su contrato").Subject;
        participacion.TenantId.Should().Be(_propietario.Id);
        participacion.ContratoAccesoId.Should().Be(_contrato);
        participacion.ClienteEmpresarialId.Should().Be(_cliente);
        participacion.EmpresaContratistaId.Should().Be(_contratista);
        participacion.Estado.Should().Be(EstadoParticipacionContrato.Activa);

        await using var ajeno = Contexto(_ajeno.Id, _administradorAjeno);
        (await ajeno.ParticipacionesContratoAcceso.IgnoreQueryFilters().Select(p => p.ContratoAccesoId).ToListAsync())
            .Should().Equal([_contratoAjeno], "RLS oculta la participación del Tenant ajeno aunque se quite el filtro de EF");
    }

    [Fact]
    public async Task Anadir_y_retirar_con_el_dominio_se_guardan_bajo_runtime()
    {
        var hoy = DiaDeNegocio.Hoy();
        await using (var contexto = Contexto(_propietario.Id, _administrador))
        {
            var contrato = await contexto.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contrato);
            contrato.AnadirParticipacion(_segundaContratista, hoy);
            await contexto.SaveChangesAsync();
        }
        await using (var contexto = Contexto(_propietario.Id, _administrador))
        {
            var contrato = await contexto.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contrato);
            contrato.Participaciones.Should().HaveCount(2);
            contrato.RetirarParticipacion(_contratista, hoy, _administrador, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        await using var lectura = Contexto(_propietario.Id, _administrador);
        var filas = await lectura.ParticipacionesContratoAcceso.Where(p => p.ContratoAccesoId == _contrato).ToListAsync();
        filas.Single(p => p.EmpresaContratistaId == _contratista).Should().Match<ParticipacionContratoAcceso>(p =>
            p.Estado == EstadoParticipacionContrato.Retirada && p.FechaRetirada == hoy && p.RetiradaPorUsuarioId == _administrador);
        filas.Single(p => p.EmpresaContratistaId == _segundaContratista).EstaActiva.Should().BeTrue();
        (await lectura.ContratosAcceso.SingleAsync(c => c.Id == _contrato)).EmpresaContratistaId
            .Should().Be(_contratista, "la columna de compatibilidad no cambia al retirar la primera participación");
    }

    [Fact]
    public async Task La_base_admite_una_sola_participacion_sin_retirar_por_Empresa_y_contrato()
    {
        var hoy = DiaDeNegocio.Hoy();
        await using var contexto = Contexto(_propietario.Id, _administrador);

        var duplicada = () => InsertarAsync(contexto, _cliente, _contratista, hoy);
        (await duplicada.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation, "la Empresa contratista ya tiene una participación activa");

        (await contexto.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "ParticipacionesContratoAcceso"
               SET "Estado" = 'Retirada', "FechaRetirada" = "FechaAlta", "RetiradaPorUsuarioId" = {_administrador}, "RetiradaEnUtc" = now()
             WHERE "ContratoAccesoId" = {_contrato} AND "EmpresaContratistaId" = {_contratista};
            """)).Should().Be(1, "el runtime puede retirar: tiene UPDATE de las columnas de la retirada");

        (await InsertarAsync(contexto, _cliente, _contratista, hoy))
            .Should().Be(1, "retirada la anterior, la misma Empresa contratista puede volver con otra participación");
    }

    [Fact]
    public async Task La_base_rechaza_que_la_contratista_sea_el_Cliente_empresarial_o_un_Cliente_que_no_es_el_del_contrato()
    {
        var hoy = DiaDeNegocio.Hoy();
        await using var contexto = Contexto(_propietario.Id, _administrador);

        var clienteComoContratista = () => InsertarAsync(contexto, _cliente, _cliente, hoy);
        (await clienteComoContratista.Should().ThrowAsync<PostgresException>())
            .Which.ConstraintName.Should().Be("CK_ParticipacionesContratoAcceso_ContratistaDistintaDelCliente");

        // Copiar otro Cliente empresarial para esquivar el CHECK no pasa: la FK compuesta exige el del contrato.
        var otroCliente = () => InsertarAsync(contexto, _otroCliente, _cliente, hoy);
        (await otroCliente.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);
    }

    [Fact]
    public async Task Un_INSERT_con_el_TenantId_de_otro_Tenant_lo_rechaza_el_WITH_CHECK()
    {
        await using var contexto = Contexto(_propietario.Id, _administrador);

        var insertar = () => contexto.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ParticipacionesContratoAcceso" ("Id", "TenantId", "ContratoAccesoId", "ClienteEmpresarialId",
                "EmpresaContratistaId", "Estado", "FechaAlta", "Version", "CreadoEnUtc", "EstaEliminado")
            VALUES ({Guid.NewGuid()}, {_ajeno.Id}, {_contrato}, {_cliente}, {_segundaContratista}, 'Activa', {DiaDeNegocio.Hoy()},
                {Guid.NewGuid()}, now(), false);
            """);

        (await insertar.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, "la política aislamiento_tenant rechaza el TenantId ajeno");
    }

    [Fact]
    public async Task El_runtime_no_borra_ni_cambia_las_coordenadas_y_soporte_solo_lee()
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
            ((long)(await leer.ExecuteScalarAsync())!).Should().Be(1, "Soporte lee las participaciones de su Tenant, y solo esas");
        }
        await using var escribirSoporte = conexion.CreateCommand();
        escribirSoporte.CommandText = "UPDATE \"ParticipacionesContratoAcceso\" SET \"Estado\" = 'Retirada';";
        (await FluentActions.Awaiting(() => escribirSoporte.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, "la migración solo concede SELECT a cae_app_soporte");
    }

    [Fact]
    public async Task Borrar_el_contrato_con_la_identidad_de_la_retirada_borra_sus_participaciones()
    {
        await using var bootstrap = Contexto(_propietario.Id);
        (await bootstrap.Database.SqlQueryRaw<bool>(
                "SELECT (rolsuper OR rolbypassrls) AS \"Value\" FROM pg_roles WHERE rolname = current_user").SingleAsync())
            .Should().BeTrue("la retirada de un Tenant de demostración usa la identidad de bootstrap");
        (await bootstrap.ParticipacionesContratoAcceso.IgnoreQueryFilters().CountAsync(p => p.ContratoAccesoId == _contrato))
            .Should().Be(1, "control positivo: el contrato tiene su participación antes de borrarlo");

        (await bootstrap.Database.ExecuteSqlAsync($"DELETE FROM \"ContratosAcceso\" WHERE \"Id\" = {_contrato};"))
            .Should().Be(1, "la participación no bloquea el borrado de su contrato");

        (await bootstrap.ParticipacionesContratoAcceso.IgnoreQueryFilters().CountAsync(p => p.ContratoAccesoId == _contrato))
            .Should().Be(0, "las participaciones se van con su contrato");
        (await bootstrap.ParticipacionesContratoAcceso.IgnoreQueryFilters().CountAsync(p => p.ContratoAccesoId == _contratoAjeno))
            .Should().Be(1, "solo se borran las del contrato pedido");
    }

    private Task<int> InsertarAsync(CaeManagerDbContext contexto, Guid cliente, Guid contratista, DateOnly alta) =>
        contexto.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ParticipacionesContratoAcceso" ("Id", "TenantId", "ContratoAccesoId", "ClienteEmpresarialId",
                "EmpresaContratistaId", "Estado", "FechaAlta", "Version", "CreadoEnUtc", "EstaEliminado")
            VALUES ({Guid.NewGuid()}, {_propietario.Id}, {_contrato}, {cliente}, {contratista}, 'Activa', {alta}, {Guid.NewGuid()}, now(), false);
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

    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null)
    {
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            usuario is null ? _cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"));
        opciones.AddInterceptors(new TenantSelladoInterceptor(tenant));
        if (usuario is not null)
            opciones.AddInterceptors(new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(),
                new CurrentUserServiceFalso(usuario.Value, Roles.Administrador, tenantOrigenId: tenantId), BaseDatosPostgresDePruebas.FirmanteContextoRls),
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
