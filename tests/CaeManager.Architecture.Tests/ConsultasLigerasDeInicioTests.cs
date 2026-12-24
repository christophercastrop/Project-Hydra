using CaeManager.Application.Dashboard.Queries;
using CaeManager.Domain.Documentos;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Sin conexión, sobre el modelo real de PostgreSQL: el pulso del equipo se agrupa por día peninsular en la base de datos y
/// el próximo vencimiento pide solo el primer día con vencimientos, las dos con el filtro de Tenant y el alcance dentro de
/// una sola sentencia. Contra PostgreSQL: <c>ConsultasLigerasDeInicioBajoRlsTests</c>.
/// </summary>
public class ConsultasLigerasDeInicioTests
{
    private static readonly Guid TrabajadorVisible = Guid.NewGuid();

    [Fact]
    public void El_pulso_del_equipo_se_agrupa_por_dia_peninsular_en_la_base_de_datos()
    {
        using var contexto = CrearContextoSinConexion();

        var sql = ObtenerPulsoEquipoQueryHandler
            .ContarPorDia(contexto.AprobacionesDocumento, contexto.Documentos, [TrabajadorVisible]).ToQueryString();

        sql.Should().Contain("AT TIME ZONE 'Europe/Madrid'").And.Contain("GROUP BY").And.MatchRegex(@"(?i)count\(");
        UnaSentenciaConTenantYAlcance(sql);
    }

    [Fact]
    public void El_proximo_vencimiento_pide_solo_el_primer_dia_con_vencimientos()
    {
        using var contexto = CrearContextoSinConexion();

        var sql = ObtenerProximoVencimientoQueryHandler.DelPrimerDiaConVencimiento(
            contexto.Documentos.Operativos(), contexto.Trabajadores, contexto.TiposDocumento,
            [TrabajadorVisible], new DateOnly(2026, 12, 23)).ToQueryString();

        sql.Should().MatchRegex(@"(?i)min\(").And.Contain("\"SustituidoEnUtc\" IS NULL");
        UnaSentenciaConTenantYAlcance(sql);
    }

    private static void UnaSentenciaConTenantYAlcance(string sql)
    {
        sql.Should().Contain("\"TenantId\"", "el filtro de Tenant del modelo sigue dentro de la sentencia");
        sql.Should().Contain(TrabajadorVisible.ToString(), "el alcance de cartera se aplica en la sentencia, no en memoria");
        sql.Trim().TrimEnd(';').Should().NotContain(";", "es una sola sentencia");
    }

    private static CaeManagerDbContext CrearContextoSinConexion()
    {
        var tenantActual = new TenantActualAmbiental { TenantId = Guid.NewGuid() };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql("Host=localhost;Database=solo-para-construir-el-modelo;Username=x;Password=x")
            .Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }
}
