using CaeManager.Domain.Common;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

public sealed partial class TurnosInboundTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_bajada_no_deja_estados_mensuales_ilegibles_para_el_binario_anterior(bool deEntidad)
    {
        await using var db = Contexto();
        await PrepararAsync(db, "AnadeToleranciaMensualDias");
        var hoy = DiaDeNegocio.Hoy();
        if (deEntidad)
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO public."EstadosEntidad"
                    ("Id","TenantId","Ambito","EntidadId","Estado","Vencidos","VencidosSinBloqueo","Urgentes",
                     "Proximos","Faltan","SinConfirmar","PendientesEnPlataforma","Requeridos","AlDia",
                     "DiaCalculo","CalculadoEnUtc","VersionCalculo")
                VALUES ({Guid.NewGuid()},{_a.Id},1,{_a.Trabajador},9,0,0,0,0,0,0,0,1,1,{hoy},now(),6)
                """);
        }
        else
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO public."EstadosRequisito"
                    ("Id","TenantId","CentroId","AmbitoTitular","TitularId","TipoDocumentoId","EstadoTalveg",
                     "BloqueaAcceso","CuentaParaCumplimiento","DiaCalculo","CalculadoEnUtc","VersionCalculo")
                VALUES ({Guid.NewGuid()},{_b.Id},{_b.Contrato.CentroId},0,{_b.Trabajador},{_b.Tipo},9,true,true,{hoy},now(),6)
                """);
        }

        await ExigirRechazoDelTurnoAsync(db, "EligeEmpresaYAdmiteEspecificosInbound",
            "Quedan estados mensuales incompatibles con la versión anterior.");
    }

    [Fact]
    public async Task La_tolerancia_mensual_conserva_los_parametros_previos_y_protege_la_personalizacion()
    {
        const string anterior = "EligeEmpresaYAdmiteEspecificosInbound";
        const string mensual = "AnadeToleranciaMensualDias";
        await using var db = Contexto();
        await PrepararAsync(db, anterior);
        var catalogo = await CatalogoAsync(db);
        await InsertarAsync(_a.Id, 35);
        await MigrarAsync(db, mensual);
        await InsertarAsync(_b.Id, 40);
        await ComprobarAsync(_a, 35, 7);
        await ComprobarAsync(_b, 40, 7);
        await VolverAsync(db, anterior, catalogo);
        await MigrarAsync(db, mensual);
        foreach (var invalido in new[] { 0, -1 })
        {
            await using var runtime = Contexto(_b, runtime: true);
            var error = await FluentActions.Awaiting(() => runtime.Database.ExecuteSqlAsync($"""
                UPDATE public."ParametrosSistema" SET "ToleranciaMensualDias" = {invalido}
                """)).Should().ThrowAsync<PostgresException>();
            error.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
            error.Which.ConstraintName.Should().Be("CK_ParametrosSistema_ToleranciaMensualDias");
        }
        await using (var app = Contexto(_a, runtime: true))
        {
            var fila = await app.ParametrosSistema.SingleAsync();
            fila.Actualizar(35, 15, 10);
            await app.SaveChangesAsync();
        }
        await ExigirRechazoDelTurnoAsync(db, anterior,
            "La reversión perdería una tolerancia mensual personalizada.");
        await ComprobarAsync(_a, 35, 10);
        await ComprobarAsync(_b, 40, 7);

        Task InsertarAsync(Guid tenant, int ambar) => db.Database.ExecuteSqlAsync($"""
            INSERT INTO public."ParametrosSistema"
                ("Id", "TenantId", "UmbralAmbarDias", "UmbralRojoDias", "HorasAvisoVisita",
                 "HorasCriticasVisita", "HoraInicioJornada", "HoraFinJornada", "HorasJornadaMensualGestor",
                 "MedicionTiempoActiva", "SegundosInactividadPausa", "ExcluirFueraDeJornadaEnMetricas",
                 "ExigeSegundoFactorTodosLosPerfiles", "GeneracionPoliticaExtension")
            VALUES ({Guid.NewGuid()}, {tenant}, {ambar}, 15, 48, 24, TIME '08:00', TIME '18:00',
                    160, false, 120, true, false, 0)
            """);

        async Task ComprobarAsync(Lado lado, int ambar, int dias)
        {
            await using var app = Contexto(lado, runtime: true);
            var fila = await app.ParametrosSistema.SingleAsync();
            fila.TenantId.Should().Be(lado.Id);
            fila.UmbralAmbarDias.Should().Be(ambar);
            fila.ToleranciaMensualDias.Should().Be(dias);
        }
    }
}
