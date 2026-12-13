using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Requisitos.Queries;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.Requisitos;

/// <summary>
/// <see cref="EquivalenciaDocumentalRepository"/> (IN-07) bajo <c>cae_app_runtime</c> con contexto firmado. X e Y son dos Tenants
/// TCE. Prueba que el alta duplicada de una equivalencia activa la rechaza el índice único y el repositorio la traduce a
/// <c>false</c> sin propagar la excepción (el nombre real del índice, truncado por PostgreSQL, es el que espera el
/// repositorio); que retirar es un UPDATE que el runtime puede hacer y que deja volver a crear la misma; y que Y no ve ni
/// retira la de X.
/// </summary>
public class EquivalenciaDocumentalRepositoryBajoRuntimeTests : IAsyncLifetime
{
    private static readonly AtributosRequisito Basicos = new(
        OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, VigenciaMeses: null, ToleranciaDias: null,
        BloqueaAcceso: true, Criterio: null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
        AmbitoDocumentoRequisito.GeneralTec);

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tceX = new("Tenant TCE X");
    private readonly Tenant _tceY = new("Tenant TCE Y");
    private readonly Guid _usuarioX = Guid.NewGuid();
    private readonly Guid _usuarioY = Guid.NewGuid();
    private TipoDocumento _certificado = null!;
    private RequisitoPlantilla _requisito = null!;
    private Guid _equivalencia;

    public async Task InitializeAsync()
    {
        await using (var contexto = Contexto(_tceX.Id))
        {
            contexto.Tenants.AddRange(_tceX, _tceY);
            var roles = await contexto.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
            Cuenta(contexto, _usuarioX, _tceX.Id, roles[Roles.GestorCae]);
            Cuenta(contexto, _usuarioY, _tceY.Id, roles[Roles.GestorCae]);
            var cliente = Empresa.CrearComoCliente("Cliente empresarial", "B10380186", false, null, null);
            contexto.Empresas.Add(cliente);
            var centro = new Centro(cliente.Id, cliente.Id, "Centro de trabajo");
            contexto.Centros.Add(centro);
            var formacion = new TipoDocumento("Formación del puesto", null, false, 0, AmbitoAplicacion.Trabajador);
            _certificado = new TipoDocumento("Certificado que también cubre", null, false, 1, AmbitoAplicacion.Trabajador);
            contexto.TiposDocumento.AddRange(formacion, _certificado);
            await contexto.SaveChangesAsync();

            var plantilla = PlantillaRequisitos.ParaCentro(centro.Id);
            _requisito = plantilla.AnadirRequisito(formacion, null, Basicos);
            contexto.PlantillasRequisitos.Add(plantilla);
            await contexto.SaveChangesAsync();
        }

        // El alta, ya bajo el runtime del Tenant X.
        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            var repositorio = new EquivalenciaDocumentalRepository(contexto);
            var equivalencia = EquivalenciaDocumental.Crear(_certificado, _requisito);
            repositorio.Agregar(equivalencia);
            (await repositorio.GuardarAltaAsync()).Should().BeTrue();
            _equivalencia = equivalencia.Id;
        }
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task La_consulta_bajo_runtime_distingue_el_tipo_archivado_en_cada_equivalencia_activa()
    {
        await using var escritura = Contexto(_tceX.Id, _usuarioX);
        var otro = new TipoDocumento("Segundo certificado", null, false, 2, AmbitoAplicacion.Trabajador);
        escritura.TiposDocumento.Add(otro);
        await escritura.SaveChangesAsync();
        var segunda = EquivalenciaDocumental.Crear(otro, _requisito);
        escritura.EquivalenciasDocumentales.Add(segunda);
        await escritura.SaveChangesAsync();

        var certificado = await escritura.TiposDocumento.SingleAsync(t => t.Id == _certificado.Id);
        certificado.Archivar(sustituto: null);
        await escritura.SaveChangesAsync();
        await ComprobarFilasAsync(propioArchivado: false);

        var propio = await escritura.TiposDocumento.SingleAsync(t => t.Id == _requisito.TipoDocumentoId);
        propio.Archivar(sustituto: null);
        await escritura.SaveChangesAsync();
        await ComprobarFilasAsync(propioArchivado: true);

        async Task ComprobarFilasAsync(bool propioArchivado)
        {
            await using var lectura = Contexto(_tceX.Id, _usuarioX);
            var consulta = new ObtenerEquivalenciasDocumentalesQueryHandler(
                lectura, new AlcanceDatosServiceFalso(), new AutorizacionInboundQuePermite());
            var datos = await consulta.Handle(new(_requisito.Id), CancellationToken.None);

            datos.Should().NotBeNull();
            datos!.Activas.Should().HaveCount(2);
            var primera = datos.Activas.Single(e => e.Id == _equivalencia);
            primera.TipoRequisitoArchivado.Should().Be(propioArchivado);
            primera.TipoEquivalenteArchivado.Should().BeTrue();
            primera.SinEfectoPorTipoArchivado.Should().BeTrue();
            var restante = datos.Activas.Single(e => e.Id == segunda.Id);
            restante.TipoRequisitoArchivado.Should().Be(propioArchivado);
            restante.TipoEquivalenteArchivado.Should().BeFalse();
            restante.SinEfectoPorTipoArchivado.Should().Be(propioArchivado);
        }
    }

    [Fact]
    public async Task Un_alta_duplicada_activa_la_rechaza_el_indice_unico_y_el_repositorio_devuelve_false()
    {
        await using var contexto = Contexto(_tceX.Id, _usuarioX);
        var repositorio = new EquivalenciaDocumentalRepository(contexto);
        (await repositorio.ExisteActivaAsync(_certificado.Id, _requisito.Id)).Should().BeTrue("control: la primera está activa");

        // Se salta ExisteActivaAsync, como dos altas que se cruzan.
        repositorio.Agregar(EquivalenciaDocumental.Crear(_certificado, _requisito));
        var guardada = await repositorio.GuardarAltaAsync();

        guardada.Should().BeFalse("el 23505 del índice único se traduce, no se propaga");
        contexto.ChangeTracker.Entries<EquivalenciaDocumental>().Should().BeEmpty("el lote fallido se descarta");
        (await contexto.EquivalenciasDocumentales.AsNoTracking().CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Retirar_es_un_UPDATE_que_el_runtime_puede_hacer_y_deja_volver_a_crearla()
    {
        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            (await contexto.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");
            var repositorio = new EquivalenciaDocumentalRepository(contexto);
            var equivalencia = (await repositorio.ObtenerPorIdAsync(_equivalencia))!;
            equivalencia.Retirar();
            await contexto.SaveChangesAsync();
        }

        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
        {
            var repositorio = new EquivalenciaDocumentalRepository(contexto);
            (await repositorio.ExisteActivaAsync(_certificado.Id, _requisito.Id)).Should().BeFalse();
            repositorio.Agregar(EquivalenciaDocumental.Crear(_certificado, _requisito));
            (await repositorio.GuardarAltaAsync()).Should().BeTrue("el índice único solo cuenta las activas");

            var filas = await contexto.EquivalenciasDocumentales.AsNoTracking().ToListAsync();
            filas.Should().HaveCount(2);
            filas.Should().ContainSingle(e => e.Activa).Which.Id.Should().NotBe(_equivalencia);
        }
    }

    [Fact]
    public async Task Otro_Tenant_TCE_no_ve_ni_retira_la_equivalencia_del_primero()
    {
        await using (var contexto = Contexto(_tceY.Id, _usuarioY))
        {
            var repositorio = new EquivalenciaDocumentalRepository(contexto);
            (await repositorio.ObtenerPorIdAsync(_equivalencia)).Should().BeNull();
            (await repositorio.ExisteActivaAsync(_certificado.Id, _requisito.Id)).Should().BeFalse();
            (await contexto.EquivalenciasDocumentales.IgnoreQueryFilters().CountAsync()).Should().Be(0, "RLS, sin el filtro de EF");
            (await contexto.Database.ExecuteSqlRawAsync(
                    "UPDATE \"EquivalenciasDocumentales\" SET \"Activa\" = false WHERE \"Id\" = {0}", _equivalencia))
                .Should().Be(0);
        }

        await using (var contexto = Contexto(_tceX.Id, _usuarioX))
            (await new EquivalenciaDocumentalRepository(contexto).ObtenerPorIdAsync(_equivalencia))!.Activa.Should().BeTrue();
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

    // Sin usuario: identidad propietaria (siembra). Con usuario: cae_app_runtime con contexto firmado.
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
