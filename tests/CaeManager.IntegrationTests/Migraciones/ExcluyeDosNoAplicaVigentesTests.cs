using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

/// <summary>
/// <c>ExcluyeDosNoAplicaVigentes</c> contra PostgreSQL real: con dos «No aplica» que ya se solapan sobre el mismo contrato de
/// acceso, requisito y sujeto, la migración no corrige filas, falla y nombra la tabla; sin solapes crea
/// <c>EX_ExcepcionesRequisito_UnNoAplicaVigente</c>, y su Down la retira. Migra como el propietario de la base de pruebas, que
/// ve todas las filas: el mensaje lo da la comprobación previa.
/// </summary>
public class ExcluyeDosNoAplicaVigentesTests : IAsyncLifetime
{
    private const string Anterior = "20261205212253_NivelSubcontrataHastaCinco";
    private static readonly DateOnly Hoy = new(2026, 12, 5);

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tenant = new("Tenant TCE");
    private readonly Guid _usuario = Guid.NewGuid();

    public Task InitializeAsync() => BaseDatosPostgresDePruebas.MigrarAsync(_cadena);

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Con_solapes_falla_nombrando_la_tabla_sin_ellos_crea_la_restriccion_y_su_Down_la_retira()
    {
        await using var contexto = Contexto();
        var migrador = contexto.GetService<IMigrator>();

        // La siembra usa el modelo actual de EF, así que va con el esquema completo y antes de deshacer hasta la migración
        // anterior: las filas se conservan y las columnas que añadan migraciones posteriores (p. ej. el contacto de
        // ContratosAcceso) desaparecen con su Down, en vez de romper un INSERT contra un esquema que aún no las tiene.
        var (contrato, requisito, respaldo) = await SembrarAsync(contexto);
        await migrador.MigrateAsync(Anterior);
        (await RestriccionAsync(contexto)).Should().Be(0, "el Down retira la restricción");

        // Sin la restricción, el esquema anterior admite dos «No aplica» del mismo requisito y sujeto que se solapan.
        var trabajador = Guid.NewGuid();
        await InsertarAsync(contexto, contrato, requisito, respaldo, trabajador, Hoy.AddDays(-3));
        await InsertarAsync(contexto, contrato, requisito, respaldo, trabajador, Hoy);

        var fallo = await FluentActions.Awaiting(() => migrador.MigrateAsync()).Should().ThrowAsync<PostgresException>();
        fallo.Which.MessageText.Should().Contain("ExcepcionesRequisito", "no corrige filas: falla y nombra la tabla");
        (await RestriccionAsync(contexto)).Should().Be(0);
        (await contexto.ExcepcionesRequisito.IgnoreQueryFilters().CountAsync()).Should().Be(2, "no borra ninguna fila");

        await contexto.Database.ExecuteSqlRawAsync(
            "DELETE FROM \"ExcepcionesRequisito\" WHERE \"SujetoId\" = {0} AND \"VigenteDesde\" = {1}", trabajador, Hoy);
        await migrador.MigrateAsync();
        (await RestriccionAsync(contexto)).Should().Be(1);

        await migrador.MigrateAsync(Anterior);
        (await RestriccionAsync(contexto)).Should().Be(0, "el Down retira la restricción");
        await migrador.MigrateAsync();
        (await RestriccionAsync(contexto)).Should().Be(1, "vuelve a aplicarse limpia");
    }

    private async Task<(Guid Contrato, Guid Requisito, Guid Respaldo)> SembrarAsync(CaeManagerDbContext contexto)
    {
        contexto.Tenants.Add(_tenant);
        var cliente = Empresa.CrearComoCliente("Cliente empresarial", "B10380186", false, null, null);
        var contratista = new Empresa("Empresa contratista", "B10380194");
        contexto.Empresas.AddRange(cliente, contratista);
        var centro = new Centro(cliente.Id, cliente.Id, "Centro de trabajo");
        contexto.Centros.Add(centro);
        // La prueba baja a un esquema anterior a ViaDeAltaCentro.
        contexto.Entry(centro).Property(c => c.ViaAlta).CurrentValue = null;
        var tipo = new TipoDocumento("Formación del puesto", null, false, 0, AmbitoAplicacion.Trabajador);
        var tipoRespaldo = new TipoDocumento("Respaldo de excepción", null, false, 1, AmbitoAplicacion.Empresa);
        contexto.TiposDocumento.AddRange(tipo, tipoRespaldo);
        var baseN2 = new RequisitoBase("b16-migracion-n2", "Base N2", "Convenio", NivelExigencia.N2);
        contexto.CatalogoRequisitosBase.Add(baseN2);
        await contexto.SaveChangesAsync();

        var plantilla = PlantillaRequisitos.ParaCentro(centro.Id);
        var requisito = plantilla.AnadirRequisito(tipo, baseN2, new AtributosRequisito(
            OrigenRequisito.Convenio, ModoVigenciaRequisito.LaPoneElDocumento, VigenciaMeses: null, ToleranciaDias: null,
            BloqueaAcceso: true, Criterio: null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
            AmbitoDocumentoRequisito.GeneralTec));
        contexto.PlantillasRequisitos.Add(plantilla);
        var contrato = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, Hoy.AddDays(-10), null, null);
        contexto.ContratosAcceso.Add(contrato);
        var respaldo = Documento.DeEmpresa(cliente.Id, tipoRespaldo.Id, Hoy, VigenciaDocumento.NoCaduca, "respaldo.pdf");
        contexto.Documentos.Add(respaldo);
        await contexto.SaveChangesAsync();
        return (contrato.Id, requisito.Id, respaldo.Id);
    }

    private Task InsertarAsync(CaeManagerDbContext contexto, Guid contrato, Guid requisito, Guid respaldo, Guid sujeto, DateOnly desde) =>
        contexto.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO "ExcepcionesRequisito"
                ("Id", "TenantId", "ContratoAccesoId", "RequisitoId", "NivelOrigenRequisito", "SujetoId", "Motivo", "AutorizadoPorNombre",
                 "AutorizadoPorCargo", "DocumentoRespaldoId", "MarcadoPorUsuarioId", "VigenteDesde", "Version", "CreadoEnUtc", "EstaEliminado")
            VALUES (gen_random_uuid(), {0}, {1}, {2}, 'N2', {3}, 'Motivo', 'Ana Ruiz', 'Cargo', {4}, {5}, {6}, gen_random_uuid(), now(), false)
            """, _tenant.Id, contrato, requisito, sujeto, respaldo, _usuario, desde);

    private static Task<int> RestriccionAsync(CaeManagerDbContext contexto) =>
        contexto.Database.SqlQueryRaw<int>(
            "SELECT count(*)::int AS \"Value\" FROM pg_constraint WHERE conname = 'EX_ExcepcionesRequisito_UnNoAplicaVigente'").SingleAsync();

    // Identidad propietaria, sin contexto RLS: la de las migraciones.
    private CaeManagerDbContext Contexto()
    {
        var tenant = new TenantActualAmbiental { TenantId = _tenant.Id };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadena, n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenant))
            .Options;
        return new(opciones, new EphemeralDataProtectionProvider(), tenant);
    }
}
