using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.EstadoMaterializado;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

public sealed partial class TurnosInboundTests
{
    [Fact]
    public async Task El_valor_por_defecto_no_permite_escribir_un_plazo_mensual_nulo()
    {
        await using var db = Contexto();
        await MigrarAsync(db, "AnadeToleranciaMensualDias");
        db.Tenants.Add(_a.Propietario);
        await db.SaveChangesAsync();
        await using var app = Contexto(_a, runtime: true);
        app.ParametrosSistema.Add(new ParametroSistema(30, 15));
        await app.SaveChangesAsync();

        var error = await FluentActions.Awaiting(() => db.Database.ExecuteSqlAsync($"""
            UPDATE public."ParametrosSistema" SET "ToleranciaMensualDias" = NULL WHERE "TenantId" = {_a.Id}
            """)).Should().ThrowAsync<PostgresException>();
        error.Which.SqlState.Should().Be(PostgresErrorCodes.NotNullViolation);
        error.Which.ColumnName.Should().Be("ToleranciaMensualDias");
        (await app.ParametrosSistema.AsNoTracking().SingleAsync()).ToleranciaMensualDias.Should().Be(7);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_solo_estado_mensual_impide_volver_al_esquema_anterior(bool enEntidad)
    {
        const string anterior = "EligeEmpresaYAdmiteEspecificosInbound";
        await using var db = Contexto();
        await PrepararAsync(db, anterior);
        var catalogo = await CatalogoAsync(db);
        await MigrarAsync(db, "AnadeToleranciaMensualDias");

        // Una sola tabla contiene el ordinal nuevo. Ningún plazo personalizado puede provocar el rechazo.
        var id = Guid.NewGuid();
        var hoy = DiaDeNegocio.Hoy();
        if (enEntidad)
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO public."EstadosEntidad"
                    ("Id", "TenantId", "Ambito", "EntidadId", "Estado", "Vencidos", "VencidosSinBloqueo",
                     "Urgentes", "Proximos", "Faltan", "SinConfirmar", "PendientesEnPlataforma",
                     "Requeridos", "AlDia", "DiaCalculo", "CalculadoEnUtc", "VersionCalculo")
                VALUES ({id}, {_b.Id}, {(short)AmbitoEstadoEntidad.Trabajador}, {_b.Trabajador},
                        {(short)EstadoDocumento.EnToleranciaMensual}, 0, 0, 0, 0, 0, 0, 0, 1, 1, {hoy}, now(), 1)
                """);
        }
        else
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO public."EstadosRequisito"
                    ("Id", "TenantId", "CentroId", "AmbitoTitular", "TitularId", "TipoDocumentoId",
                     "EstadoTalveg", "BloqueaAcceso", "CuentaParaCumplimiento", "DiaCalculo",
                     "CalculadoEnUtc", "VersionCalculo")
                VALUES ({id}, {_b.Id}, {_b.Contrato.CentroId}, {(short)AmbitoAplicacion.Trabajador},
                        {_b.Trabajador}, {_b.Tipo}, {(short)EstadoTalvegRequisito.EnToleranciaMensual},
                        false, true, {hoy}, now(), 1)
                """);
        }

        await ExigirRechazoDelTurnoAsync(db, anterior,
            "Quedan estados mensuales incompatibles con la versión anterior.");

        // La fila sigue intacta. Con un estado que el binario anterior entiende, la vuelta sí se admite.
        var cambios = enEntidad
            ? await db.Database.ExecuteSqlAsync($"""
                UPDATE public."EstadosEntidad" SET "Estado" = {(short)EstadoDocumento.Vigente}
                WHERE "Id" = {id} AND "Estado" = 9
                """)
            : await db.Database.ExecuteSqlAsync($"""
                UPDATE public."EstadosRequisito" SET "EstadoTalveg" = {(short)EstadoTalvegRequisito.Vigente}
                WHERE "Id" = {id} AND "EstadoTalveg" = 9
                """);
        cambios.Should().Be(1);
        await VolverAsync(db, anterior, catalogo);
    }
}
