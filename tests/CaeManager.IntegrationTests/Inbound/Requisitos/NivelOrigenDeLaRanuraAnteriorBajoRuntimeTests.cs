using CaeManager.Application.Common;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.CatalogoBase;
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
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.Requisitos;

/// <summary>
/// El disparador <c>requisito_plantilla_nivel_origen_ranura_anterior</c> de la migración <c>AnadeEsquemaRequisitosOla1</c>,
/// bajo <c>cae_app_runtime</c> con contexto firmado: la ranura anterior del relevo no conoce <c>NivelOrigen</c> y su INSERT
/// llega sin la columna. El disparador lo calcula con el mismo CASE del relleno, rama a rama, y no toca un valor explícito.
/// Se retira con el disparador (ver el <c>shortcut</c> de la migración).
/// </summary>
public class NivelOrigenDeLaRanuraAnteriorBajoRuntimeTests : IAsyncLifetime
{
    private const string Funcion = "requisito_plantilla_nivel_origen_ranura_anterior";

    private static readonly AtributosRequisito Basicos = new(
        OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, VigenciaMeses: null, ToleranciaDias: null,
        BloqueaAcceso: true, Criterio: null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
        AmbitoDocumentoRequisito.GeneralTec);

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tceX = new("Tenant TCE X");
    private readonly Guid _usuarioX = Guid.NewGuid();
    private readonly Dictionary<NivelExigencia, Guid> _bases = [];
    private Guid _molde;
    private Guid _tipoLibre;

    public async Task InitializeAsync()
    {
        await using var contexto = Contexto(_tceX.Id);
        await contexto.Database.MigrateAsync();
        contexto.Tenants.Add(_tceX);
        var roles = await contexto.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
        Cuenta(contexto, _usuarioX, _tceX.Id, roles[Roles.GestorCae]);
        var cliente = Empresa.CrearComoCliente("Cliente empresarial", "B10380186", false, null, null);
        contexto.Empresas.Add(cliente);
        var centro = new Centro(cliente.Id, cliente.Id, "Centro de trabajo");
        contexto.Centros.Add(centro);
        var tipoMolde = new TipoDocumento("Formación del puesto", null, false, 0, AmbitoAplicacion.Trabajador);
        var tipoLibre = new TipoDocumento("Reconocimiento médico", null, false, 1, AmbitoAplicacion.Trabajador);
        contexto.TiposDocumento.AddRange(tipoMolde, tipoLibre);
        foreach (var nivel in new[] { NivelExigencia.N1, NivelExigencia.N2, NivelExigencia.N3 })
        {
            var requisitoBase = new RequisitoBase($"ranura-{nivel.ToString().ToLowerInvariant()}", $"Base {nivel}", "Norma", nivel);
            contexto.CatalogoRequisitosBase.Add(requisitoBase);
            _bases[nivel] = requisitoBase.Id;
        }
        await contexto.SaveChangesAsync();

        // El molde da las columnas que la ranura anterior sí conoce; el requisito bajo prueba va en el tipo libre.
        var plantilla = PlantillaRequisitos.ParaCentro(centro.Id);
        _molde = plantilla.AnadirRequisito(tipoMolde, null, Basicos).Id;
        contexto.PlantillasRequisitos.Add(plantilla);
        await contexto.SaveChangesAsync();
        _tipoLibre = tipoLibre.Id;
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    // Cada fila aísla una rama del CASE: con base N3 decide solo el origen, con origen Actividad decide solo la base. Las dos
    // primeras combinaciones las rechaza el dominio (exagerar el origen sobre la base), no la base de datos: aquí solo prueban
    // que cada disyunción del CASE cuenta por sí sola.
    [Theory]
    [InlineData("LegalN1", NivelExigencia.N3, "N1")]
    [InlineData("Convenio", NivelExigencia.N3, "N2")]
    [InlineData("Actividad", NivelExigencia.N1, "N1")]
    [InlineData("Actividad", NivelExigencia.N2, "N2")]
    [InlineData("Actividad", NivelExigencia.N3, "N3")]
    [InlineData("PropioTenant", null, "N3")]
    public async Task El_INSERT_sin_nivel_de_la_ranura_anterior_lo_recibe_con_la_regla_del_relleno(
        string origen, NivelExigencia? nivelBase, string esperado)
    {
        var id = await InsertarComoRanuraAnteriorAsync(origen, nivelBase is { } n ? _bases[n] : null, nivelExplicito: null);

        (await NivelAsync(id)).Should().Be(esperado);
    }

    [Fact]
    public async Task Un_nivel_explicito_no_lo_toca_el_disparador()
    {
        // Con base N1 el CASE daría N1: si el disparador recalculara siempre, el N2 explícito se perdería.
        var id = await InsertarComoRanuraAnteriorAsync("Actividad", _bases[NivelExigencia.N1], nivelExplicito: "N2");

        (await NivelAsync(id)).Should().Be("N2");
    }

    [Fact]
    public async Task La_funcion_del_disparador_fija_el_search_path_y_corre_como_quien_inserta()
    {
        await using var propietario = await PropietarioAsync();
        await using var orden = new NpgsqlCommand(
            $"""
            SELECT p.prosecdef, array_to_string(p.proconfig, ';'),
                   (SELECT array_agg(g.tgname::text) FROM pg_trigger g
                    WHERE g.tgfoid = p.oid AND g.tgrelid = 'public."RequisitosPlantilla"'::regclass AND NOT g.tgisinternal),
                   (SELECT pg_get_triggerdef(g.oid) FROM pg_trigger g WHERE g.tgfoid = p.oid AND NOT g.tgisinternal)
            FROM pg_proc p WHERE p.oid = 'public.{Funcion}()'::regprocedure;
            """, propietario);
        await using var lector = await orden.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue();

        lector.GetBoolean(0).Should().BeFalse("sin SECURITY DEFINER: corre con los privilegios del runtime");
        lector.GetString(1).Should().Be("search_path=pg_catalog, pg_temp");
        lector.GetFieldValue<string[]>(2).Should().Equal(Funcion);
        lector.GetString(3).Should().Contain("BEFORE INSERT ON ").And.Contain("FOR EACH ROW EXECUTE FUNCTION");
    }

    /// <summary>
    /// El INSERT tal como lo escribe la ranura anterior: sin <c>NivelOrigen</c> (ni el resto de columnas de la ola 1), salvo que
    /// el test pase un nivel explícito, como haría la versión nueva.
    /// </summary>
    private async Task<Guid> InsertarComoRanuraAnteriorAsync(string origen, Guid? requisitoBaseId, string? nivelExplicito)
    {
        var id = Guid.NewGuid();
        var columnaNivel = nivelExplicito is null ? "" : ", \"NivelOrigen\"";
        var valorNivel = nivelExplicito is null ? "" : ", @nivel";
        var sql =
            $"""
            INSERT INTO "RequisitosPlantilla"
                ("Id", "TenantId", "PlantillaId", "TipoDocumentoId", "RequisitoBaseId", "Origen", "Entidad", "ModoVigencia",
                 "VigenciaMeses", "ToleranciaDias", "BloqueaAcceso", "Criterio", "SePideA", "TiposContratacion", "Equivalencias",
                 "AmbitoDocumento", "Activo"{columnaNivel})
            SELECT @id, m."TenantId", m."PlantillaId", @tipo, @base, @origen, m."Entidad", m."ModoVigencia",
                   m."VigenciaMeses", m."ToleranciaDias", m."BloqueaAcceso", m."Criterio", m."SePideA", m."TiposContratacion",
                   m."Equivalencias", m."AmbitoDocumento", true{valorNivel}
            FROM "RequisitosPlantilla" m WHERE m."Id" = @molde;
            """;
        var parametros = new List<NpgsqlParameter>
        {
            new("id", NpgsqlDbType.Uuid) { Value = id },
            new("tipo", NpgsqlDbType.Uuid) { Value = _tipoLibre },
            new("base", NpgsqlDbType.Uuid) { Value = (object?)requisitoBaseId ?? DBNull.Value },
            new("origen", NpgsqlDbType.Varchar) { Value = origen },
            new("molde", NpgsqlDbType.Uuid) { Value = _molde },
        };
        if (nivelExplicito is not null)
            parametros.Add(new("nivel", NpgsqlDbType.Varchar) { Value = nivelExplicito });

        await using var contexto = Contexto(_tceX.Id, _usuarioX);
        (await contexto.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");
        (await contexto.Database.ExecuteSqlRawAsync(sql, parametros)).Should().Be(1, "control: el runtime ve el molde y su Tenant");
        return id;
    }

    private async Task<string> NivelAsync(Guid requisitoId)
    {
        await using var propietario = await PropietarioAsync();
        await using var orden = new NpgsqlCommand("SELECT \"NivelOrigen\" FROM \"RequisitosPlantilla\" WHERE \"Id\" = @id", propietario);
        orden.Parameters.AddWithValue("id", requisitoId);
        return (string)(await orden.ExecuteScalarAsync())!;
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
