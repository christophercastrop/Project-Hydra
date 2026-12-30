using System.Reflection;
using System.Text.RegularExpressions;
using CaeManager.Application.Inbound.AccesoFisico.Bitacora;
using CaeManager.Application.Inbound.AccesoFisico.Informes;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Buscar la salida de cada entrada es lo caro de la bitácora de ingresos. Decir si la salida se registró sin carné la busca otra
/// vez, así que solo puede hacerlo la página que se pinta: ni los recuentos ni el informe de permanencia, que leen el periodo
/// entero. Sin conexión, sobre el SQL que EF genera para PostgreSQL.
/// </summary>
public class LecturasDeLaBitacoraDeIngresosTests
{
    [Fact]
    public void Solo_la_pagina_busca_dos_veces_la_salida_y_lo_hace_en_la_sentencia_que_ya_esta_limitada()
    {
        using var contexto = CrearContextoSinConexion();
        var universo = Universo(contexto);

        Lecturas(universo.Where(i => i.SalidaUtc == null).Select(i => i.EntradaId)).Should().Be(2, "la entrada y su salida");
        Lecturas(universo.Select(i => i.CentroId).Distinct()).Should().Be(1, "las opciones de los filtros no emparejan nada");

        var pagina = universo.OrderByDescending(i => i.EntradaUtc).ThenByDescending(i => i.EntradaId).Skip(0).Take(50);
        Lecturas(pagina).Should().Be(3, "la entrada, la hora de su salida y si fue sin carné");
        pagina.ToQueryString().Should().NotContain("LATERAL", "una unión lateral buscaría la salida de todo el periodo antes de limitar la página");
    }

    [Fact]
    public void El_informe_de_permanencia_busca_una_sola_vez_la_salida_de_cada_entrada()
    {
        using var contexto = CrearContextoSinConexion();
        var sinMedio = typeof(ObtenerInformePermanenciaQueryHandler).GetMethod("SinMedioDeSalida", BindingFlags.Static | BindingFlags.NonPublic)!;

        var ingresos = (IQueryable<IngresoBitacoraDto>)sinMedio.Invoke(null, [Universo(contexto)])!;

        Lecturas(ingresos.OrderByDescending(i => i.EntradaUtc).ThenByDescending(i => i.EntradaId).Take(512)).Should().Be(2);
    }

    [Fact]
    public void Pedir_el_medio_al_contar_las_entradas_sin_salida_sigue_sumando_otra_busqueda()
    {
        using var contexto = CrearContextoSinConexion();
        var abiertas = Universo(contexto).Where(i => i.SalidaUtc == null);
        var sinMedio = Lecturas(abiertas.Select(i => i.EntradaId));
        Lecturas(abiertas.Select(i => new { i.EntradaId, i.SalidaSinCarne })).Should().Be(sinMedio + 1);
    }

    private static int Lecturas(IQueryable consulta)
    {
        // B037. Cada movimiento comprueba por Id que no se rectificó, incluso al listar los Centros.
        // Esa comprobación no busca la salida. Se exige exactamente una por lectura de movimientos.
        // Termina en la entrada citada: repetir el Centro, el Trabajador o el tipo aparta a PostgreSQL de su índice único.
        const string tabla = @"FROM (?:[a-z_]+\.)?""RegistrosAcceso""";
        const string rectificacion = @"NOT EXISTS\s*\(\s*SELECT 1\s+" + tabla
            + @" AS (?<r>\w+)\s+WHERE (?:(?!\bSELECT\b).)*?\k<r>\.""EntradaRectificadaId"" = \w+\.""Id""\s*\)";
        var sql = consulta.ToQueryString();
        var rectificaciones = Regex.Matches(sql, rectificacion, RegexOptions.Singleline).Count;
        var movimientos = Regex.Matches(sql, tabla).Count - rectificaciones;
        rectificaciones.Should().Be(movimientos, "cada movimiento debe excluir las entradas rectificadas una sola vez");
        return movimientos;
    }

    private static IQueryable<IngresoBitacoraDto> Universo(CaeManagerDbContext contexto)
    {
        var metodo = typeof(ObtenerBitacoraIngresosQueryHandler).GetMethod("Universo", BindingFlags.Static | BindingFlags.NonPublic)!;
        var consulta = new ObtenerBitacoraIngresosQuery(Desde: new DateOnly(2026, 12, 1), Hasta: new DateOnly(2026, 12, 24));
        return (IQueryable<IngresoBitacoraDto>)metodo.Invoke(null, [contexto, contexto, contexto, contexto.Empresas, consulta, null])!;
    }

    private static CaeManagerDbContext CrearContextoSinConexion()
    {
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql("Host=localhost;Database=solo-para-construir-el-modelo;Username=x;Password=x")
            .Options;
        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), new TenantActualAmbiental { TenantId = Guid.NewGuid() });
    }
}
