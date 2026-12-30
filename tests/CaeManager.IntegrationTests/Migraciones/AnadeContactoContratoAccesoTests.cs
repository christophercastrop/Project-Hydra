using CaeManager.Application.Common;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Tenants;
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
/// Esquema de <c>AnadeContactoContratoAcceso</c> (B-06 y B-08): el contacto de la Empresa contratista del alta, en
/// <c>ContratosAcceso</c>. Los contratos que ya existen al desplegar quedan sin contacto (las columnas admiten nulos y no
/// se rellenan), un contrato nuevo guarda el que fija el dominio, y el CHECK <c>CK_ContratosAcceso_ContactoCompleto</c>
/// rechaza un contacto a medias o en blanco aunque la escritura se salte el dominio.
///
/// <para>
/// La base se siembra con el modelo actual y se deshace hasta la migración anterior: la fila sigue, las dos columnas
/// desaparecen y vuelven a nacer vacías al aplicar la migración, como en staging y producción.
/// </para>
/// </summary>
public class AnadeContactoContratoAccesoTests : IAsyncLifetime
{
    private const string MigracionDelCambio = "20261212100000_AnadeContactoContratoAcceso";

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionDeClonQueSeDeshace();
    private Guid _tenant;
    private Guid _cliente;
    private Guid _contratista;
    private Guid _centro;
    private Guid _contratoAnterior;

    public async Task InitializeAsync()
    {
        await using var contexto = NuevoContexto();
        await contexto.Database.MigrateAsync();
        var tenantPropietario = new Tenant("Tenant TCE");
        contexto.Tenants.Add(tenantPropietario);
        await contexto.SaveChangesAsync();
        _tenant = tenantPropietario.Id;

        using var ambito = AmbitoTenantExplicito.Establecer(_tenant);
        contexto.ParametrosSistema.Add(new ParametroSistema(umbralAmbarDias: 30, umbralRojoDias: 15));
        var cliente = Empresa.CrearComoCliente("Cliente empresarial", "B12345674", false, null, null);
        var contratista = new Empresa("Empresa contratista", "B10380186");
        contexto.Empresas.AddRange(cliente, contratista);
        await contexto.SaveChangesAsync();
        var centro = new Centro(cliente.Id, cliente.Id, "Planta norte");
        contexto.Centros.Add(centro);
        // La prueba baja a un esquema anterior a ViaDeAltaCentro.
        contexto.Entry(centro).Property(c => c.ViaAlta).CurrentValue = null;
        await contexto.SaveChangesAsync();
        (_cliente, _contratista, _centro) = (cliente.Id, contratista.Id, centro.Id);

        var contrato = NuevoContrato();
        contrato.EstablecerContacto("Javier Lacasa Pérez", "administracion@contratista.example");
        contexto.ContratosAcceso.Add(contrato);
        await contexto.SaveChangesAsync();
        _contratoAnterior = contrato.Id;

        var migraciones = contexto.Database.GetMigrations().ToList();
        var indice = migraciones.IndexOf(MigracionDelCambio);
        indice.Should().BeGreaterThan(0, "la migración del cambio existe en el ensamblado y no es la línea base");
        await contexto.GetService<IMigrator>().MigrateAsync(migraciones[indice - 1]);
    }

    public async Task DisposeAsync() => await BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Un_contrato_anterior_queda_sin_contacto_y_uno_nuevo_guarda_el_suyo()
    {
        await MigrarAsync();

        await using var contexto = NuevoContexto();
        using (AmbitoTenantExplicito.Establecer(_tenant))
        {
            var nuevo = NuevoContrato();
            nuevo.EstablecerContacto("Javier Lacasa Pérez", "administracion@contratista.example");
            contexto.ContratosAcceso.Add(nuevo);
            await contexto.SaveChangesAsync();

            var contactos = await contexto.ContratosAcceso.IgnoreQueryFilters()
                .Select(c => new { c.Id, c.ContactoNombre, c.ContactoCorreo })
                .ToDictionaryAsync(c => c.Id);

            contactos[_contratoAnterior].Should().BeEquivalentTo(
                new { ContactoNombre = (string?)null, ContactoCorreo = (string?)null },
                "la migración no rellena el contacto de los contratos que ya existen");
            contactos[nuevo.Id].Should().BeEquivalentTo(
                new { ContactoNombre = "Javier Lacasa Pérez", ContactoCorreo = "administracion@contratista.example" });
        }
    }

    [Theory]
    [InlineData("'Javier'", "NULL")]
    [InlineData("NULL", "'a@b.example'")]
    [InlineData("'   '", "'a@b.example'")]
    [InlineData("'Javier'", "' '")]
    public async Task El_CHECK_rechaza_un_contacto_a_medias_o_en_blanco(string nombre, string correo)
    {
        await MigrarAsync();

        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            $"UPDATE public.\"ContratosAcceso\" SET \"ContactoNombre\" = {nombre}, \"ContactoCorreo\" = {correo} WHERE \"Id\" = @id",
            conexion);
        comando.Parameters.AddWithValue("id", _contratoAnterior);

        var error = await FluentActions.Awaiting(() => comando.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();
        error.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        error.Which.ConstraintName.Should().Be("CK_ContratosAcceso_ContactoCompleto");
    }

    [Fact]
    public async Task El_CHECK_admite_el_contacto_entero_o_ninguno()
    {
        await MigrarAsync();

        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        foreach (var (nombre, correo) in new[] { ("'Javier'", "'a@b.example'"), ("NULL", "NULL") })
        {
            await using var comando = new NpgsqlCommand(
                $"UPDATE public.\"ContratosAcceso\" SET \"ContactoNombre\" = {nombre}, \"ContactoCorreo\" = {correo} WHERE \"Id\" = @id",
                conexion);
            comando.Parameters.AddWithValue("id", _contratoAnterior);
            (await comando.ExecuteNonQueryAsync()).Should().Be(1);
        }
    }

    private async Task MigrarAsync()
    {
        await using var contexto = NuevoContexto();
        await contexto.GetService<IMigrator>().MigrateAsync();
    }

    private ContratoAcceso NuevoContrato() =>
        ContratoAcceso.Crear(_cliente, _centro, _contratista, new DateOnly(2026, 12, 1), null, null);

    private CaeManagerDbContext NuevoContexto()
    {
        var tenant = new TenantPorAmbito();
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadena, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenant))
            .Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class TenantPorAmbito : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual;
    }
}
