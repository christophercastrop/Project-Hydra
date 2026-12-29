using System.Linq.Expressions;
using System.Reflection;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// La carga de evidencias por lotes de contratos se traduce a SQL y pide solo las columnas de <see cref="IEvidenciaValorable"/>:
/// ni la referencia del archivo, ni su huella, ni el motivo del rechazo.
/// </summary>
public class ProyeccionEvidenciasInboundTests
{
    [Fact]
    public void La_proyeccion_pide_solo_las_columnas_que_usa_la_valoracion()
    {
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql("Host=localhost;Database=solo-para-construir-el-modelo;Username=x;Password=x")
            .Options;
        using var contexto = new CaeManagerDbContext(
            options, new EphemeralDataProtectionProvider(), new TenantActualAmbiental { TenantId = Guid.NewGuid() });
        var tipo = typeof(IEvidenciasInboundQueryContext).Assembly
            .GetType("CaeManager.Application.Inbound.ContratosAcceso.AptosHoy.EvidenciaValorable", throwOnError: true)!;
        var proyeccion = (LambdaExpression)tipo.GetProperty("DeEvidencia", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
        var evidencias = contexto.EvidenciasInbound.AsNoTracking();

        var sql = evidencias.Provider.CreateQuery(Expression.Call(
            typeof(Queryable), nameof(Queryable.Select), [typeof(EvidenciaInbound), tipo], evidencias.Expression, proyeccion))
            .ToQueryString();

        var seleccion = sql[sql.IndexOf("SELECT", StringComparison.Ordinal)..sql.IndexOf("FROM", StringComparison.Ordinal)];
        var columnas = contexto.Model.FindEntityType(typeof(EvidenciaInbound))!.GetProperties()
            .Where(p => seleccion.Contains($"\"{p.GetColumnName()}\"", StringComparison.Ordinal)).Select(p => p.Name);
        // EnCorreccion se calcula con la cadena de evidencias. No existe como columna.
        contexto.Model.FindEntityType(typeof(EvidenciaInbound))!
            .FindProperty(nameof(IEvidenciaValorable.EnCorreccion)).Should().BeNull();
        ProyeccionCompleta(columnas).Should().BeTrue();
    }

    [Fact]
    public void La_proyeccion_detecta_una_omision_una_columna_ajena_y_una_duplicada()
    {
        var campos = typeof(IEvidenciaValorable).GetProperties().Where(p => p.GetMethod!.IsAbstract)
            .Select(p => p.Name).ToArray();
        ProyeccionCompleta(campos).Should().BeTrue();
        ProyeccionCompleta(campos.Skip(1)).Should().BeFalse();
        ProyeccionCompleta(campos.Append("ArchivoUrl")).Should().BeFalse();
        ProyeccionCompleta(campos.Append(nameof(IEvidenciaValorable.EnCorreccion))).Should().BeFalse();
    }

    private static bool ProyeccionCompleta(IEnumerable<string> columnas)
    {
        var esperadas = typeof(IEvidenciaValorable).GetProperties().Select(p => p.Name);
        return columnas.Append(nameof(IEvidenciaValorable.EnCorreccion)).Order(StringComparer.Ordinal)
            .SequenceEqual(esperadas.Order(StringComparer.Ordinal));
    }
}
