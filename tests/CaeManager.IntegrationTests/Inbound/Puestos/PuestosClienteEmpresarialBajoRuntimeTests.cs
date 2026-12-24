using CaeManager.Application.Inbound.Puestos;
using CaeManager.Application.Inbound.Puestos.Commands.CrearPuesto;
using CaeManager.Application.Inbound.Puestos.Commands.EditarPuesto;
using CaeManager.Application.Inbound.Puestos.Queries;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.Puestos;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.Puestos;

/// <summary>
/// Puestos propios y habilitados de un Cliente empresarial bajo <c>cae_app_runtime</c> con contexto firmado: RLS aísla las tres
/// tablas por Tenant sin ayuda del filtro de EF y no deja escribir filas de otro, el runtime no borra, y las FK compuestas no
/// dejan pedir un documento de otro Tenant ni habilitar para un Cliente empresarial el puesto de otro.
/// </summary>
public class PuestosClienteEmpresarialBajoRuntimeTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _propietario = new("Tenant propietario");
    private readonly Tenant _ajeno = new("Tenant ajeno");
    private readonly Guid _administrador = Guid.NewGuid();
    private readonly Guid _administradorAjeno = Guid.NewGuid();
    private Siembra _propio = null!;
    private Siembra _otro = null!;

    private sealed record Siembra(Guid Cliente, Guid OtroCliente, TipoDocumento Tipo, Guid Puesto, Guid Version);

    public async Task InitializeAsync()
    {
        await using (var contexto = Contexto(_propietario.Id))
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.AddRange(_propietario, _ajeno);
            var roles = await contexto.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
            Cuenta(contexto, _administrador, _propietario.Id, roles[Roles.Administrador]);
            Cuenta(contexto, _administradorAjeno, _ajeno.Id, roles[Roles.Administrador]);
            _propio = await SembrarAsync(contexto);
        }
        await using (var contexto = Contexto(_ajeno.Id))
            _otro = await SembrarAsync(contexto);
    }

    private static async Task<Siembra> SembrarAsync(CaeManagerDbContext contexto)
    {
        var cliente = Empresa.CrearComoCliente("Cliente empresarial", "B10380186", false, null, null);
        var otroCliente = Empresa.CrearComoCliente("Otro Cliente empresarial", "B10380202", false, null, null);
        var tipo = new TipoDocumento("Formación del puesto", null, false, 0, AmbitoAplicacion.Trabajador);
        contexto.Empresas.AddRange(cliente, otroCliente);
        contexto.TiposDocumento.Add(tipo);
        await contexto.SaveChangesAsync();

        var puesto = new PuestoClienteEmpresarial(cliente.Id, "Montaje", "7121", [tipo]);
        contexto.PuestosClienteEmpresarial.Add(puesto);
        contexto.HabilitacionesPuestoClienteEmpresarial.Add(HabilitacionPuestoClienteEmpresarial.DelPropio(puesto, true));
        await contexto.SaveChangesAsync();
        return new(cliente.Id, otroCliente.Id, tipo, puesto.Id, puesto.Version);
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Los_puestos_de_otro_Tenant_son_invisibles_aunque_se_quite_el_filtro_de_EF()
    {
        await using var contexto = Contexto(_propietario.Id, _administrador);
        (await contexto.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");

        (await contexto.PuestosClienteEmpresarial.IgnoreQueryFilters().Select(p => p.Id).ToListAsync()).Should().Equal(_propio.Puesto);
        (await contexto.HabilitacionesPuestoClienteEmpresarial.IgnoreQueryFilters().Select(h => h.PuestoPropioId).ToListAsync())
            .Should().Equal(_propio.Puesto);
        (await contexto.PuestosClienteEmpresarial.IgnoreQueryFilters().SelectMany(p => p.Documentos).Select(d => d.PuestoId).ToListAsync())
            .Should().Equal(_propio.Puesto);
        (await contexto.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM \"DocumentosPuestoClienteEmpresarial\"").SingleAsync())
            .Should().Be(1);

        await using var contextoAjeno = Contexto(_ajeno.Id, _administradorAjeno);
        (await contextoAjeno.PuestosClienteEmpresarial.IgnoreQueryFilters().Select(p => p.Id).ToListAsync())
            .Should().Equal([_otro.Puesto], "y al revés");
    }

    [Theory]
    [InlineData("PuestosClienteEmpresarial")]
    [InlineData("DocumentosPuestoClienteEmpresarial")]
    [InlineData("HabilitacionesPuestoClienteEmpresarial")]
    public async Task El_runtime_no_borra_y_no_escribe_filas_con_el_TenantId_de_otro(string tabla)
    {
        await using var contexto = Contexto(_propietario.Id, _administrador);

        // La tabla sale de InlineData, no de un usuario.
        var nombre = "\"" + tabla + "\"";
        var borrado = "DELETE FROM " + nombre + ";";
        var actualizacion = "UPDATE " + nombre + " SET \"Id\" = \"Id\";";
        var traslado = "UPDATE " + nombre + " SET \"TenantId\" = {0};";

        var borrar = () => contexto.Database.ExecuteSqlRawAsync(borrado);
        (await borrar.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, "la migración no concede DELETE a cae_app_runtime");

        (await contexto.Database.ExecuteSqlRawAsync(actualizacion))
            .Should().Be(1, "control positivo: actualiza la fila de su Tenant y no la del otro");

        var moverAlAjeno = () => contexto.Database.ExecuteSqlRawAsync(traslado, _ajeno.Id);
        (await moverAlAjeno.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, "WITH CHECK de aislamiento_tenant");
    }

    [Fact]
    public async Task Los_handlers_no_leen_ni_cambian_los_puestos_de_otro_Tenant_ni_con_acceso_total_en_el_suyo()
    {
        await using (var contexto = Contexto(_propietario.Id, _administrador))
        {
            var editar = new EditarPuestoCommandHandler(new PuestoClienteEmpresarialRepository(contexto), new TipoDocumentoRepository(contexto),
                new AlcanceDatosServiceFalso(), contexto, new AutorizacionInboundQuePermite());
            (await editar.Handle(new EditarPuestoCommand(_otro.Puesto, new DatosPuesto("Cambiado", null, []), _otro.Version), default))
                .Error.Should().Be(PuestosErrores.NoEncontrado);

            var leer = new ObtenerPuestosQueryHandler(contexto, contexto, contexto, contexto, new AlcanceDatosServiceFalso(),
                new AutorizacionInboundQuePermite());
            var ajeno = await leer.Handle(new ObtenerPuestosQuery(_otro.Cliente), default);
            ajeno.ClienteEmpresarialId.Should().BeNull();
            ajeno.Puestos.Should().BeEmpty();
            var propio = await leer.Handle(new ObtenerPuestosQuery(_propio.Cliente), default);
            propio.Puestos.Should().ContainSingle(p => p.EsPropio, "control positivo")
                .Which.Documentos.Should().ContainSingle().Which.TipoDocumentoId.Should().Be(_propio.Tipo.Id);
        }

        await using var contextoAjeno = Contexto(_ajeno.Id, _administradorAjeno);
        (await contextoAjeno.PuestosClienteEmpresarial.SingleAsync(p => p.Id == _otro.Puesto)).Nombre.Should().Be("Montaje");
    }

    [Fact]
    public async Task Crear_y_editar_guardan_el_puesto_su_habilitacion_y_sus_documentos()
    {
        Guid creado;
        await using (var contexto = Contexto(_propietario.Id, _administrador))
        {
            var crear = new CrearPuestoCommandHandler(new PuestoClienteEmpresarialRepository(contexto), contexto,
                new TipoDocumentoRepository(contexto), new AlcanceDatosServiceFalso(), contexto, new AutorizacionInboundQuePermite());
            var resultado = await crear.Handle(
                new CrearPuestoCommand(_propio.Cliente, new DatosPuesto("Soldadura", "7312", [_propio.Tipo.Id])), default);
            resultado.EsExitoso.Should().BeTrue();
            creado = resultado.Valor;
        }

        foreach (var (tipos, activos) in new (Guid[], int)[] { ([], 0), ([_propio.Tipo.Id], 1) })
        {
            await using var contexto = Contexto(_propietario.Id, _administrador);
            var version = await contexto.PuestosClienteEmpresarial.Where(p => p.Id == creado).Select(p => p.Version).SingleAsync();
            var editar = new EditarPuestoCommandHandler(new PuestoClienteEmpresarialRepository(contexto), new TipoDocumentoRepository(contexto),
                new AlcanceDatosServiceFalso(), contexto, new AutorizacionInboundQuePermite());
            (await editar.Handle(new EditarPuestoCommand(creado, new DatosPuesto("Soldadura", null, tipos), version), default))
                .EsExitoso.Should().BeTrue();

            await using var lectura = Contexto(_propietario.Id, _administrador);
            var leido = await lectura.PuestosClienteEmpresarial.Include(p => p.Documentos).SingleAsync(p => p.Id == creado);
            leido.Documentos.Should().ContainSingle("quitar y volver a pedir un documento usa la misma fila");
            leido.Documentos.Count(d => d.Activo).Should().Be(activos);
            (await lectura.HabilitacionesPuestoClienteEmpresarial.SingleAsync(h => h.PuestoPropioId == creado)).Habilitado.Should().BeTrue();
        }
    }

    [Fact]
    public async Task Un_puesto_no_pide_un_documento_de_otro_Tenant()
    {
        await using var contexto = Contexto(_propietario.Id, _administrador);
        contexto.PuestosClienteEmpresarial.Add(new PuestoClienteEmpresarial(_propio.Cliente, "Con documento ajeno", null, [_otro.Tipo]));
        await DebeFallarAsync(contexto, PostgresErrorCodes.ForeignKeyViolation);
    }

    [Fact]
    public async Task No_se_habilita_para_un_Cliente_empresarial_el_puesto_propio_de_otro()
    {
        await using var contexto = Contexto(_propietario.Id, _administrador);
        var trasladar = () => contexto.Database.ExecuteSqlRawAsync(
            "UPDATE \"HabilitacionesPuestoClienteEmpresarial\" SET \"ClienteEmpresarialId\" = {0};", _propio.OtroCliente);
        (await trasladar.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation, "la FK al puesto propio incluye su Cliente empresarial");
    }

    [Fact]
    public async Task El_nombre_no_se_repite_dentro_del_mismo_Cliente_empresarial()
    {
        await using (var contexto = Contexto(_propietario.Id, _administrador))
        {
            contexto.PuestosClienteEmpresarial.Add(new PuestoClienteEmpresarial(_propio.OtroCliente, "Montaje", null, []));
            await contexto.SaveChangesAsync();
        }
        await using (var contexto = Contexto(_propietario.Id, _administrador))
        {
            contexto.PuestosClienteEmpresarial.Add(new PuestoClienteEmpresarial(_propio.Cliente, "Montaje", null, []));
            await DebeFallarAsync(contexto, PostgresErrorCodes.UniqueViolation);
        }
    }

    [Fact]
    public async Task Soporte_lee_los_puestos_de_su_Tenant_y_no_los_escribe()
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
            leer.CommandText = "SELECT count(*) FROM \"PuestosClienteEmpresarial\";";
            ((long)(await leer.ExecuteScalarAsync())!).Should().Be(1, "Soporte TALVEG lee el puesto de su Tenant y no el ajeno");
        }
        await using var escribir = conexion.CreateCommand();
        escribir.CommandText = "UPDATE \"HabilitacionesPuestoClienteEmpresarial\" SET \"Habilitado\" = false;";
        (await FluentActions.Awaiting(() => escribir.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, "la migración solo concede SELECT a cae_app_soporte");
    }

    private static async Task DebeFallarAsync(CaeManagerDbContext contexto, string sqlState) =>
        (await FluentActions.Awaiting(() => contexto.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>())
            .WithInnerException<PostgresException>().Which.SqlState.Should().Be(sqlState);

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
