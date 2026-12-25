using System.Data;
using System.Data.Common;
using System.Text.RegularExpressions;
using CaeManager.Application.Alertas;
using CaeManager.Application.Documentos;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Sin conexión, sobre el modelo real de PostgreSQL y con las selecciones de documentos que usa Alertas: la lectura de los
/// vencimientos que adelanta un Centro de Trabajo se traduce entera, cada rama lleva el filtro de Tenant, y cuesta una sentencia si
/// ningún Centro tiene periodicidad y tres si la tiene. Un interceptor impide abrir la conexión y responde en lugar del servidor, así
/// que no prueba resultados ni planes: eso es de integración.
/// </summary>
public class TraduccionDeVencimientosEnCentrosTests
{
    private static readonly DateOnly Hoy = new(2026, 12, 24);

    [Fact]
    public async Task Sin_periodicidades_es_una_sola_sentencia()
    {
        var sentencias = await LeerAsync([], desde: null);

        ConFiltroDeTenant(sentencias.Should().ContainSingle().Which);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Hasta_seis_periodicidades_van_en_una_rama_cada_una_por_ambito(bool conPrimerDia)
    {
        var sentencias = await LeerAsync([6, 12, 12, 24], desde: conPrimerDia ? Hoy : null);

        sentencias.Should().HaveCount(3, "requisitos con periodicidad, Centros sin gestión CAE y pares en una sola unión");
        Ramas(sentencias[2]).Should().HaveCount(6, "tres periodicidades distintas, para documentos de Trabajador y de Empresa");
    }

    [Fact]
    public async Task Con_mas_de_seis_periodicidades_queda_una_rama_por_ambito()
    {
        var sentencias = await LeerAsync([1, 2, 3, 4, 6, 12, 24], desde: Hoy);

        sentencias.Should().HaveCount(3);
        Ramas(sentencias[2]).Should().HaveCount(2);
    }

    private static string[] Ramas(string sql)
    {
        sql.Trim().TrimEnd(';').Should().NotContain(";", "todas las ramas van en una sola sentencia");
        var ramas = Regex.Split(sql, @"\bUNION ALL\b");
        foreach (var rama in ramas)
        {
            ConFiltroDeTenant(rama);
            rama.Should().Contain("\"FechaEmision\"", "la cota de emisión se aplica en la base de datos");
        }

        return ramas;
    }

    private static void ConFiltroDeTenant(string sql) =>
        sql.Should().Contain("\"TenantId\"").And.Contain("\"PeriodicidadEspecialMeses\"");

    private static async Task<IReadOnlyList<string>> LeerAsync(int[] periodicidades, DateOnly? desde)
    {
        var sinConexion = new RespuestasSinConexion(periodicidades);
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql("Host=localhost;Database=solo-para-construir-el-modelo;Username=x;Password=x")
            .AddInterceptors(sinConexion)
            .Options;
        await using var contexto = new CaeManagerDbContext(
            options, new EphemeralDataProtectionProvider(), new TenantActualAmbiental { TenantId = Guid.NewGuid() });
        var visibles = new List<Guid> { Guid.NewGuid() };

        var adelantados = await VencimientosEnCentros.LeerAdelantadosAsync(
            DocumentosConAlertaDeVigencia.DeTrabajador(contexto, contexto, contexto, contexto, visibles, Hoy),
            DocumentosConAlertaDeVigencia.DeEmpresaConCualquierVigencia(contexto, contexto, contexto, visibles),
            contexto, contexto, contexto, contexto, visibles, desde, Hoy.AddDays(30), CancellationToken.None);

        adelantados.Should().BeEmpty("el interceptor no devuelve ningún par");
        return sinConexion.Sentencias;
    }

    /// <summary>La primera sentencia recibe un requisito por periodicidad; las demás, ninguna fila.</summary>
    private sealed class RespuestasSinConexion(int[] periodicidades) : DbCommandInterceptor, IDbConnectionInterceptor
    {
        public List<string> Sentencias { get; } = [];

        public ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default) => new(InterceptionResult.Suppress());

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Sentencias.Add(command.CommandText);
            var filas = new DataTable();
            filas.Columns.Add("TipoDocumentoId", typeof(Guid));
            filas.Columns.Add("CentroId", typeof(Guid));
            filas.Columns.Add("CentroNombre", typeof(string));
            filas.Columns.Add("ClienteEmpresarialId", typeof(Guid));
            filas.Columns.Add("Meses", typeof(int));
            if (Sentencias.Count == 1)
                foreach (var meses in periodicidades)
                    filas.Rows.Add(Guid.NewGuid(), Guid.NewGuid(), $"Centro {meses}", Guid.NewGuid(), meses);

            return new(InterceptionResult<DbDataReader>.SuppressWithResult(filas.CreateDataReader()));
        }
    }
}
