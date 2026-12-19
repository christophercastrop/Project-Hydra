using CaeManager.Domain.Inbound.InformacionCentro;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.InformacionCentro;

public class CuestionarioInduccionBajoRuntimeTests(DosTenantsTceFixture datos) : IClassFixture<DosTenantsTceFixture>
{
    [Fact]
    public async Task Solo_el_Tenant_propietario_con_autor_firmado_y_version_publicada_conserva_las_revisiones()
    {
        var centro = await datos.CrearCentroAsync(datos.X, "B10380186", "Planta norte");
        var ahora = DateTime.UtcNow.AddMinutes(-5);
        var hoy = DateOnly.FromDateTime(ahora);
        VersionInformacionCentro.ArchivoPublicado Archivo(char letra) =>
            new($"{datos.X.Id:N}/centro-{letra}.pdf", "centro.pdf", new string(letra, 64));
        var documento = DocumentoInformacionCentro.Publicar(centro, "Instrucciones", TipoInformacionCentro.InformacionRiesgos,
            ModalidadAcuseInformacion.Leido, Archivo('a'), datos.AdministradorX, ahora, hoy);
        await using var contexto = datos.Runtime(datos.X);
        contexto.DocumentosInformacionCentro.Add(documento);
        await contexto.SaveChangesAsync();

        CuestionarioInduccionCentro Crear(Guid usuario, CuestionarioInduccionCentro? anterior = null) =>
            CuestionarioInduccionCentro.Configurar(documento, documento.VersionVigente.Id, 80,
                [new PreguntaInduccion("Pregunta", ["Uno", "Dos"], 1)], usuario, DateTime.UtcNow, anterior);
        var primera = Crear(datos.AdministradorX);
        contexto.Add(primera);
        await contexto.SaveChangesAsync();
        var segunda = Crear(datos.AdministradorX, primera);
        contexto.Add(segunda);
        await contexto.SaveChangesAsync();

        await using var lectura = datos.Runtime(datos.X);
        var revisiones = await lectura.Set<CuestionarioInduccionCentro>().OrderBy(c => c.Revision).ToListAsync();
        revisiones.Should().HaveCount(2);
        revisiones[1].AnteriorId.Should().Be(primera.Id);
        revisiones[1].Evaluar(documento, segunda.Id, [1]).SuperaMinimo.Should().BeTrue();
        await using var otro = datos.Runtime(datos.Y);
        (await otro.Set<CuestionarioInduccionCentro>().IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        var permisos = await lectura.Database.SqlQueryRaw<bool>("""
            SELECT has_table_privilege(current_user, 'public."CuestionariosInduccionCentro"', 'INSERT')
                AND NOT has_table_privilege(current_user, 'public."CuestionariosInduccionCentro"', 'UPDATE,DELETE,TRUNCATE')
                AND row_security_active('public."CuestionariosInduccionCentro"'::regclass) AS "Value"
            """).SingleAsync();
        permisos.Should().BeTrue();

        async Task Rechazar(CuestionarioInduccionCentro cuestionario, string restriccion)
        {
            await using var intento = datos.Runtime(datos.X);
            intento.Add(cuestionario);
            var fallo = await FluentActions.Awaiting(() => intento.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>();
            fallo.Which.InnerException.Should().BeOfType<PostgresException>().Which.ConstraintName.Should().Be(restriccion);
        }
        await Rechazar(Crear(datos.AdministradorY, segunda), "CK_CuestionarioInduccion_Vigencia");
        var futura = CuestionarioInduccionCentro.Configurar(documento, documento.VersionVigente.Id, 80,
            primera.Preguntas, datos.AdministradorX, DateTime.UtcNow.AddYears(10), segunda);
        await Rechazar(futura, "CK_CuestionarioInduccion_Vigencia");
        await Rechazar(Crear(datos.AdministradorX, primera), "UX_CuestionarioInduccion_Revision");

        var obsoleta = Crear(datos.AdministradorX, segunda);
        documento.PublicarVersion(Archivo('b'), "Segunda versión", datos.AdministradorX, DateTime.UtcNow, hoy);
        await contexto.SaveChangesAsync();
        await Rechazar(obsoleta, "CK_CuestionarioInduccion_Vigencia");
        var nueva = Crear(datos.AdministradorX);
        contexto.Add(nueva);
        await contexto.SaveChangesAsync();
        nueva.Revision.Should().Be(1);
        await using (var migrador = datos.ParaComprobarReversion())
        {
            var migracion = new global::CaeManager.Migrations.PostgreSQL.Migrations.CuestionariosInduccionCentro();
            var comandos = migrador.GetService<IMigrationsSqlGenerator>().Generate(migracion.DownOperations);
            await using var tx = await migrador.Database.BeginTransactionAsync();
            var sql = string.Join(Environment.NewLine, comandos.Select(c => c.CommandText));
            await using var reversion = migrador.Database.GetDbConnection().CreateCommand();
            reversion.CommandText = sql;
            reversion.Transaction = tx.GetDbTransaction();
            var fallo = await FluentActions.Awaiting(() => reversion.ExecuteNonQueryAsync())
                .Should().ThrowAsync<PostgresException>();
            fallo.Which.ConstraintName.Should().Be("CK_CuestionarioInduccion_ReversionConHistorial");
            await tx.RollbackAsync();
        }
        (await lectura.Set<CuestionarioInduccionCentro>().CountAsync()).Should().Be(3);
    }
}
