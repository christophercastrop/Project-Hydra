using CaeManager.Application.DocumentosIa;
using CaeManager.Application.DocumentosIa.Common;
using CaeManager.Domain.Common;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.DocumentosIa;

public class RouterExtraccionMetadatosDocumentoIaServiceTests
{
    [Fact]
    public async Task Parsea_fecha_emision_fecha_vencimiento_y_firma_de_los_campos_libres()
    {
        var campos = new Dictionary<string, string?>
        {
            ["fechaEmision"] = "2026-01-15",
            ["fechaVencimiento"] = "2027-01-15",
            ["tieneFirma"] = "true",
            ["aseguradora"] = "Mapfre"
        };
        var auditoriaId = Guid.NewGuid();
        var router = new DocumentAIRouterServiceFalso(
            Result.Exito(new ExtraccionEstructuradaDto("Póliza de seguro", campos, 95, null) { AuditoriaId = auditoriaId }));
        var servicio = new RouterExtraccionMetadatosDocumentoIaService(router);

        var resultado = await servicio.ExtraerAsync([1, 2, 3], "Reconocimiento médico");

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.TipoDetectado.Should().Be("Póliza de seguro");
        resultado.Valor.FechaEmisionDetectada.Should().Be(new DateOnly(2026, 1, 15));
        resultado.Valor.FechaVencimientoDetectada.Should().Be(new DateOnly(2027, 1, 15));
        resultado.Valor.TieneFirma.Should().BeTrue();
        resultado.Valor.ConfianzaGeneral.Should().Be(95);
        resultado.Valor.AuditoriaId.Should().Be(auditoriaId);
    }

    /// <summary>El nombre del trabajador que leyó la IA llega a la verificación para la alerta de titular; vacío es «no leído».</summary>
    [Theory]
    [InlineData("  MUELLER SCHMIDT, JUERGEN ", "MUELLER SCHMIDT, JUERGEN")]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public async Task Lee_el_nombre_del_trabajador_y_trata_el_vacio_como_no_leido(string? leido, string? esperado)
    {
        var router = new DocumentAIRouterServiceFalso(Result.Exito(new ExtraccionEstructuradaDto(
            "A1", new Dictionary<string, string?> { ["nombreTrabajador"] = leido }, 98, null)));

        var resultado = await new RouterExtraccionMetadatosDocumentoIaService(router).ExtraerAsync([1, 2, 3], "A1");

        resultado.Valor.NombreTitularDetectado.Should().Be(esperado);
    }

    /// <summary>El empleador sale solo de sus campos: la empresa que emite el documento (<c>nombreEmpresa</c>) no lo es.</summary>
    [Fact]
    public async Task Lee_el_empleador_de_sus_campos_y_no_de_la_empresa_que_emite()
    {
        var campos = new Dictionary<string, string?> { ["nombreEmpresa"] = "Centro de Formación Demo", ["cifEmpresa"] = "B10380186" };
        var servicio = new RouterExtraccionMetadatosDocumentoIaService(
            new DocumentAIRouterServiceFalso(Result.Exito(new ExtraccionEstructuradaDto("Formación", campos, 98, null))));

        var sinEmpleador = await servicio.ExtraerAsync([1, 2, 3], "Formación");
        campos["nombreEmpleador"] = " Montajes Norte, S.L. ";
        campos["identificadorFiscalEmpleador"] = "  ";
        var conEmpleador = await servicio.ExtraerAsync([1, 2, 3], "Formación");

        sinEmpleador.Valor.NombreEmpleadorDetectado.Should().BeNull();
        sinEmpleador.Valor.IdentificadorEmpleadorDetectado.Should().BeNull();
        conEmpleador.Valor.NombreEmpleadorDetectado.Should().Be("Montajes Norte, S.L.");
        conEmpleador.Valor.IdentificadorEmpleadorDetectado.Should().BeNull();
    }

    [Fact]
    public async Task Propaga_las_paginas_sin_leer_de_una_lectura_parcial()
    {
        var router = new DocumentAIRouterServiceFalso(Result.Exito(new ExtraccionEstructuradaDto(
            "Certificado", new Dictionary<string, string?>(), 90, null, PaginasSinLeer: 26)));

        var resultado = await new RouterExtraccionMetadatosDocumentoIaService(router).ExtraerAsync([1, 2, 3], "Certificado");

        resultado.Valor.PaginasSinLeer.Should().Be(26);
    }

    [Fact]
    public async Task Devuelve_null_de_forma_tolerante_cuando_faltan_o_no_se_pueden_interpretar_los_campos()
    {
        var campos = new Dictionary<string, string?> { ["tieneFirma"] = "no-es-un-booleano" };
        var router = new DocumentAIRouterServiceFalso(
            Result.Exito(new ExtraccionEstructuradaDto(null, campos, 40, "documento borroso")));
        var servicio = new RouterExtraccionMetadatosDocumentoIaService(router);

        var resultado = await servicio.ExtraerAsync([1, 2, 3], "Apto médico");

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.FechaEmisionDetectada.Should().BeNull();
        resultado.Valor.FechaVencimientoDetectada.Should().BeNull();
        resultado.Valor.TieneFirma.Should().BeNull();
    }

    [Fact]
    public async Task Propaga_el_fallo_del_router_sin_modificarlo()
    {
        var router = new DocumentAIRouterServiceFalso(
            Result.Fallo<ExtraccionEstructuradaDto>(Error.Crear("DocumentAIProvider.NoConfigurado", "no disponible")));
        var servicio = new RouterExtraccionMetadatosDocumentoIaService(router);

        var resultado = await servicio.ExtraerAsync([1, 2, 3], "Apto médico");

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("DocumentAIProvider.NoConfigurado");
    }
}
