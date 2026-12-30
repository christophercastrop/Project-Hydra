using CaeManager.Application.Common;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.Requisitos;

/// <summary>
/// Esquema de la ola 1 de requisitos (migración <c>AnadeEsquemaRequisitosOla1</c>) bajo <c>cae_app_runtime</c> con contexto
/// firmado. X e Y son dos Tenants TCE. Prueba que <c>ExcepcionesRequisito</c> y <c>EquivalenciasDocumentales</c> tienen RLS
/// forzada y sin DELETE, que Y ve cero filas de X, que la base rechaza un «No aplica» N1 aunque se salte el dominio y que subir
/// a N1 un requisito con «No aplica» falla por la FK con propagación; y que el relleno del nivel de los requisitos que ya
/// existían sigue la regla del dominio y nunca deja un legal como N3.
/// </summary>
public class RequisitosOla1BajoRuntimeTests : IAsyncLifetime
{
    private const string MigracionDelCambio = "20261124213453_AnadeEsquemaRequisitosOla1";
    private static readonly DateOnly Hoy = CaeManager.Domain.Common.DiaDeNegocio.Hoy();

    private static readonly AtributosRequisito Basicos = new(
        OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, VigenciaMeses: null, ToleranciaDias: null,
        BloqueaAcceso: true, Criterio: null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
        AmbitoDocumentoRequisito.GeneralTec);

    // Parte de todo aplicado; un test vuelve a la migración anterior y reaplica la del cambio.
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionDeClonQueSeDeshace();
    private readonly Tenant _tceX = new("Tenant TCE X");
    private readonly Tenant _tceY = new("Tenant TCE Y");
    private readonly Guid _usuarioX = Guid.NewGuid();
    private readonly Guid _usuarioY = Guid.NewGuid();
    private Guid _requisitoN2;
    private Guid _excepcion;
    private Guid _equivalencia;
    private readonly Dictionary<string, Guid> _porOrigen = [];

    public async Task InitializeAsync()
    {
        await using var contexto = Contexto(_tceX.Id);
        await contexto.Database.MigrateAsync();
        contexto.Tenants.AddRange(_tceX, _tceY);
        var roles = await contexto.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
        Cuenta(contexto, _usuarioX, _tceX.Id, roles[Roles.GestorCae]);
        Cuenta(contexto, _usuarioY, _tceY.Id, roles[Roles.GestorCae]);
        var cliente = Empresa.CrearComoCliente("Cliente empresarial", "B10380186", false, null, null);
        var contratista = new Empresa("Empresa contratista", "B10380194");
        contexto.Empresas.AddRange(cliente, contratista);
        var centro = new Centro(cliente.Id, cliente.Id, "Centro de trabajo");
        contexto.Centros.Add(centro);
        // La prueba baja a un esquema anterior a ViaDeAltaCentro.
        contexto.Entry(centro).Property(c => c.ViaAlta).CurrentValue = null;
        var tipo = new TipoDocumento("Formación del puesto", null, false, 0, AmbitoAplicacion.Trabajador);
        var certificado = new TipoDocumento("Certificado que también cubre", null, false, 1, AmbitoAplicacion.Trabajador);
        var tipoRespaldo = new TipoDocumento("Respaldo de excepción", null, false, 2, AmbitoAplicacion.Empresa);
        contexto.TiposDocumento.AddRange(tipo, certificado, tipoRespaldo);
        var baseN1 = new RequisitoBase("ola1-n1", "Base N1", "Norma", NivelExigencia.N1);
        var baseN2 = new RequisitoBase("ola1-n2", "Base N2", "Convenio", NivelExigencia.N2);
        contexto.CatalogoRequisitosBase.AddRange(baseN1, baseN2);
        await contexto.SaveChangesAsync();

        var plantilla = PlantillaRequisitos.ParaCentro(centro.Id);
        var n2 = plantilla.AnadirRequisito(tipo, baseN2, Basicos with { Origen = OrigenRequisito.Convenio });
        foreach (var (origen, requisitoBase) in new (OrigenRequisito, RequisitoBase?)[]
                 { (OrigenRequisito.LegalN1, baseN1), (OrigenRequisito.Actividad, baseN1), (OrigenRequisito.PropioTenant, null) })
        {
            var otroTipo = new TipoDocumento($"Tipo {origen}", null, false, 3 + _porOrigen.Count, AmbitoAplicacion.Trabajador);
            contexto.TiposDocumento.Add(otroTipo);
            _porOrigen[origen.ToString()] = plantilla.AnadirRequisito(otroTipo, requisitoBase, Basicos with { Origen = origen }).Id;
        }
        contexto.PlantillasRequisitos.Add(plantilla);
        var contrato = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, Hoy.AddDays(-10), null, null);
        contexto.ContratosAcceso.Add(contrato);
        var respaldo = Documento.DeEmpresa(cliente.Id, tipoRespaldo.Id, Hoy, VigenciaDocumento.NoCaduca, "respaldo.pdf");
        contexto.Documentos.Add(respaldo);
        await contexto.SaveChangesAsync();

        var excepcion = ExcepcionRequisito.Marcar(contrato.Id, n2, null, "Visita sin trabajos", "Ana Ruiz", "Directora de PRL",
            respaldo.Id, _usuarioX, Hoy, null, Hoy);
        var equivalencia = EquivalenciaDocumental.Crear(certificado, n2);
        contexto.ExcepcionesRequisito.Add(excepcion);
        contexto.EquivalenciasDocumentales.Add(equivalencia);
        await contexto.SaveChangesAsync();
        (_requisitoN2, _excepcion, _equivalencia) = (n2.Id, excepcion.Id, equivalencia.Id);
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Theory]
    [InlineData("ExcepcionesRequisito")]
    [InlineData("EquivalenciasDocumentales")]
    public async Task Las_tablas_nuevas_tienen_RLS_forzada_con_la_politica_de_aislamiento(string tabla)
    {
        await using var propietario = await PropietarioAsync();
        await using var orden = new NpgsqlCommand(
            $"""
            SELECT c.relrowsecurity, c.relforcerowsecurity,
                   (SELECT array_agg(p.polname::text ORDER BY p.polname) FROM pg_policy p WHERE p.polrelid = c.oid)
            FROM pg_class c WHERE c.oid = 'public."{tabla}"'::regclass;
            """, propietario);
        await using var lector = await orden.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue();

        lector.GetBoolean(0).Should().BeTrue("ENABLE ROW LEVEL SECURITY");
        lector.GetBoolean(1).Should().BeTrue("FORCE ROW LEVEL SECURITY");
        lector.GetFieldValue<string[]>(2).Should().Equal("aislamiento_tenant");
    }

    [Theory]
    [InlineData("ExcepcionesRequisito", "VigenteHasta", "RequisitoId")]
    [InlineData("EquivalenciasDocumentales", "Activa", "RequisitoId")]
    public async Task El_runtime_lee_inserta_y_edita_lo_editable_sin_borrar_y_Soporte_no_toca(string tabla, string editable, string fija)
    {
        await using var propietario = await PropietarioAsync();

        async Task<bool> Privilegio(string sql, string rol, string objeto)
        {
            await using var orden = new NpgsqlCommand(sql, propietario);
            orden.Parameters.AddWithValue("rol", rol);
            orden.Parameters.AddWithValue("objeto", objeto);
            return (bool)(await orden.ExecuteScalarAsync())!;
        }

        Task<bool> Tabla(string rol, string privilegio) =>
            Privilegio($"SELECT has_table_privilege(@rol, 'public.\"{tabla}\"', @objeto)", rol, privilegio);
        Task<bool> Columna(string rol, string columna) =>
            Privilegio($"SELECT has_column_privilege(@rol, 'public.\"{tabla}\"', @objeto, 'UPDATE')", rol, columna);

        (await Tabla("cae_app_runtime", "SELECT")).Should().BeTrue();
        (await Tabla("cae_app_runtime", "INSERT")).Should().BeTrue();
        (await Tabla("cae_app_runtime", "DELETE")).Should().BeFalse("retirar es editar, no borrar (D-23)");
        (await Columna("cae_app_runtime", editable)).Should().BeTrue(editable);
        foreach (var columna in new[] { "Id", "TenantId", fija })
            (await Columna("cae_app_runtime", columna)).Should().BeFalse($"{columna}: ni el Tenant ni la identidad se reescriben");
        foreach (var rol in new[] { "cae_app_soporte", "cae_app_aprovisionamiento" })
            foreach (var privilegio in new[] { "SELECT", "INSERT", "UPDATE", "DELETE" })
                (await Tabla(rol, privilegio)).Should().BeFalse($"{rol}: {privilegio}");
    }

    [Fact]
    public async Task Otro_Tenant_TCE_ve_cero_filas_y_no_toca_las_del_primero()
    {
        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            (await contexto.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");
            (await contexto.ExcepcionesRequisito.IgnoreQueryFilters().Select(e => e.Id).ToListAsync()).Should().Equal([_excepcion]);
            (await contexto.EquivalenciasDocumentales.IgnoreQueryFilters().Select(e => e.Id).ToListAsync()).Should().Equal([_equivalencia]);
        }

        await using (var contexto = Contexto(_tceY.Id, _usuarioY))
        {
            (await contexto.ExcepcionesRequisito.IgnoreQueryFilters().CountAsync()).Should().Be(0, "RLS, sin el filtro de EF");
            (await contexto.EquivalenciasDocumentales.IgnoreQueryFilters().CountAsync()).Should().Be(0);
            (await contexto.Database.ExecuteSqlRawAsync(
                    "UPDATE \"ExcepcionesRequisito\" SET \"VigenteHasta\" = {0} WHERE \"Id\" = {1}", Hoy, _excepcion))
                .Should().Be(0, "la RLS no deja al Tenant Y retirar el «No aplica» del X");
            (await contexto.Database.ExecuteSqlRawAsync(
                    "UPDATE \"EquivalenciasDocumentales\" SET \"Activa\" = false WHERE \"Id\" = {0}", _equivalencia))
                .Should().Be(0);
        }
    }

    [Fact]
    public async Task La_base_rechaza_un_No_aplica_N1_aunque_se_salte_el_dominio()
    {
        await using var propietario = await PropietarioAsync();
        await using var orden = new NpgsqlCommand(
            """
            INSERT INTO "ExcepcionesRequisito"
                ("Id", "TenantId", "ContratoAccesoId", "RequisitoId", "NivelOrigenRequisito", "Motivo", "AutorizadoPorNombre",
                 "AutorizadoPorCargo", "DocumentoRespaldoId", "MarcadoPorUsuarioId", "VigenteDesde", "Version", "CreadoEnUtc", "EstaEliminado")
            SELECT gen_random_uuid(), e."TenantId", e."ContratoAccesoId", @legal, 'N1', 'Motivo', 'Ana Ruiz', 'Cargo',
                   e."DocumentoRespaldoId", e."MarcadoPorUsuarioId", e."VigenteDesde", gen_random_uuid(), now(), false
            FROM "ExcepcionesRequisito" e WHERE e."Id" = @excepcion;
            """, propietario);
        orden.Parameters.AddWithValue("legal", _porOrigen[nameof(OrigenRequisito.LegalN1)]);
        orden.Parameters.AddWithValue("excepcion", _excepcion);

        var fallo = await FluentActions.Awaiting(() => orden.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();

        fallo.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        fallo.Which.ConstraintName.Should().Be("CK_ExcepcionesRequisito_NuncaN1");
    }

    [Fact]
    public async Task Subir_a_N1_un_requisito_con_No_aplica_falla_y_otro_cambio_de_nivel_se_propaga()
    {
        await using var contexto = Contexto(_tceX.Id, _usuarioX);

        var subir = () => contexto.Database.ExecuteSqlRawAsync(
            "UPDATE \"RequisitosPlantilla\" SET \"Origen\" = 'LegalN1', \"NivelOrigen\" = 'N1' WHERE \"Id\" = {0}", _requisitoN2);
        var fallo = await subir.Should().ThrowAsync<PostgresException>();
        fallo.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        fallo.Which.ConstraintName.Should().Be("CK_ExcepcionesRequisito_NuncaN1");

        // Control: la propagación funciona bajo el runtime, así que el rechazo de arriba es el CHECK y no un fallo de permisos.
        (await contexto.Database.ExecuteSqlRawAsync(
            "UPDATE \"RequisitosPlantilla\" SET \"Origen\" = 'Actividad', \"NivelOrigen\" = 'N3' WHERE \"Id\" = {0}", _requisitoN2))
            .Should().Be(1);
        (await contexto.ExcepcionesRequisito.AsNoTracking().SingleAsync(e => e.Id == _excepcion))
            .NivelOrigenRequisito.Should().Be(NivelExigencia.N3);
    }

    [Fact]
    public async Task El_relleno_del_nivel_sigue_la_regla_del_dominio_y_nunca_deja_un_legal_en_N3()
    {
        await using (var contexto = Contexto(_tceX.Id))
        {
            var migraciones = contexto.Database.GetMigrations().ToList();
            var anterior = migraciones[migraciones.IndexOf(MigracionDelCambio) - 1];
            var migrador = contexto.GetService<IMigrator>();
            await migrador.MigrateAsync(anterior);
            await migrador.MigrateAsync();
        }

        await using var propietario = await PropietarioAsync();
        await using var orden = new NpgsqlCommand("SELECT \"Id\", \"NivelOrigen\" FROM \"RequisitosPlantilla\"", propietario);
        var niveles = new Dictionary<Guid, string>();
        await using (var lector = await orden.ExecuteReaderAsync())
            while (await lector.ReadAsync())
                niveles[lector.GetGuid(0)] = lector.GetString(1);

        niveles.Should().HaveCount(4, "control: el relleno ve todas las filas");
        niveles[_requisitoN2].Should().Be("N2");
        niveles[_porOrigen[nameof(OrigenRequisito.LegalN1)]].Should().Be("N1");
        niveles[_porOrigen[nameof(OrigenRequisito.Actividad)]].Should().Be("N1", "adopta una base N1");
        niveles[_porOrigen[nameof(OrigenRequisito.PropioTenant)]].Should().Be("N3");
    }

    private async Task<NpgsqlConnection> PropietarioAsync()
    {
        var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        return conexion;
    }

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

    // Sin usuario: identidad propietaria (siembra y lectura de control). Con usuario: cae_app_runtime con contexto firmado.
    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null)
    {
        ICurrentUserService? usuarioActual = usuario is { } id ? new CurrentUserServiceFalso(id, Roles.GestorCae, tenantOrigenId: tenantId) : null;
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
