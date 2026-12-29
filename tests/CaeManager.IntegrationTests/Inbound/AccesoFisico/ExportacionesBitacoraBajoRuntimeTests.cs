using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CaeManager.Application.Auditoria;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Bitacora;
using CaeManager.Application.Inbound.AccesoFisico.Informes;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;
using CaeManager.Web.Features.Inbound.AccesoFisico;
using CaeManager.Web.Features.Inbound.AccesoFisico.Recursos;
using CaeManager.Web.Reportes;
using ClosedXML.Excel;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using PdfSharp.Fonts;
using UglyToad.PdfPig;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AccesoFisico;

public class ExportacionesBitacoraBajoRuntimeTests : EscenarioAccesoInbound
{
    [Fact]
    public async Task Las_tres_exportaciones_excluyen_datos_y_recuentos_ajenos()
    {
        var norte = await SembrarAccesoAsync(Tce, Tec, "Norte", "Ana");
        await SembrarAccesoAsync(OtroTce, OtroTec, "Sur", "Luis");
        await SembrarFueraDeVisibilidadAsync(norte);
        var dia = BitacoraIngresosUi.Dia(Hoy.AddDays(-1));
        GlobalFontSettings.FontResolver ??= new EmbeddedFontResolver();

        await ExportarAsync(Tce, "Ana Norte", "Norte", "Sur", dia, [norte.Contrato.ClienteEmpresarialId]);
        await using (var otro = Runtime(OtroTce))
            (await otro.RegistrosAuditoria.AnyAsync(r => r.Accion == RegistroAuditoria.AccionExportacion)).Should().BeFalse();
        await ExportarAsync(OtroTce, "Luis Sur", "Sur", "Norte", dia);
    }

    // A-2: el contrato es visible, pero su Empresa contratista queda fuera del ámbito de lectura de Empresas (cartera sin
    // Empresas). Las tres exportaciones conservan la fila y su recuento, con el rótulo «Empresa no disponible».
    [Fact]
    public async Task Las_tres_exportaciones_conservan_la_fila_sin_nombrar_a_la_Empresa_contratista_fuera_de_cartera()
    {
        await SembrarAccesoAsync(Tce, Tec, "Norte", "Ana");
        var dia = BitacoraIngresosUi.Dia(Hoy.AddDays(-1));
        GlobalFontSettings.FontResolver ??= new EmbeddedFontResolver();

        await ExportarAsync(Tce, "Ana Norte", "Norte", "Sur", dia, empresasVisibles: []);
    }

    // Esta entrada pasa la RLS del Tenant TCE Norte. Solo la visibilidad efectiva del Cliente empresarial la excluye.
    private async Task SembrarFueraDeVisibilidadAsync(Acceso norte)
    {
        await using var contexto = Runtime(Tce);
        var empresa = Empresa.CrearComoCliente("Cliente empresarial Oeste", "B10380210", false, null, null);
        var centro = new Centro(empresa.Id, empresa.Id, "Nave Oeste");
        contexto.Empresas.Add(empresa);
        contexto.Centros.Add(centro);
        await contexto.SaveChangesAsync();
        var contrato = ContratoAcceso.Crear(empresa.Id, centro.Id, norte.Contrato.EmpresaContratistaId, Hoy.AddDays(-10), null, null);
        contexto.ContratosAcceso.Add(contrato);
        var trabajador = Guid.NewGuid();
        var credencial = CredencialAcceso.Emitir(new CredencialAcceso.Sujeto(Tec.Id, trabajador, "Eva Oeste", "00000000T"),
            Tce.Usuario, DateTime.UtcNow.AddDays(-2), serieAnterior: null);
        contexto.CredencialesAcceso.Add(credencial);
        await contexto.SaveChangesAsync();
        contexto.RegistrosAcceso.Add(RegistroAcceso.Registrar(TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb,
            new RegistroAcceso.LugarRegistroAcceso(centro.Id, contrato.Id, contrato.EmpresaContratistaId),
            new RegistroAcceso.Sujeto(credencial.Id, Tec.Id, trabajador, "Eva Oeste"),
            VeredictoRegistroAcceso.Autorizado, DiaDeNegocio.InicioEnUtc(Hoy.AddDays(-1)).AddHours(15),
            DateTime.UtcNow, Tce.Usuario, null, Guid.NewGuid()));
        await contexto.SaveChangesAsync();
    }

    private async Task ExportarAsync(Sesion sesion, string trabajador, string zona, string zonaAjena, string dia,
        IReadOnlyList<Guid>? clientesEmpresarialesVisibles = null, IReadOnlyList<Guid>? empresasVisibles = null)
    {
        await using var contexto = Runtime(sesion);
        var visibilidad = new AlcanceDatosServiceFalso(clienteIds: clientesEmpresarialesVisibles, empresaIds: empresasVisibles);
        var capacidad = new AutorizacionInbound(sesion.UsuarioActual);
        var servicios = new ServiceCollection();
        servicios.AddLogging();
        servicios.AddLocalization();
        servicios.AddMediatR(c => c.RegisterServicesFromAssemblyContaining<ObtenerBitacoraIngresosQuery>());
        servicios.AddSingleton<IRequestHandler<ObtenerBitacoraIngresosQuery, BitacoraIngresosDto>>(
            new ObtenerBitacoraIngresosQueryHandler(contexto, contexto, contexto, contexto, visibilidad, capacidad, sesion.UsuarioActual));
        servicios.AddSingleton<IRequestHandler<ObtenerInformePermanenciaQuery, InformePermanenciaDto>>(
            new ObtenerInformePermanenciaQueryHandler(contexto, contexto, contexto, contexto, visibilidad, capacidad, sesion.UsuarioActual));
        await using var proveedor = servicios.BuildServiceProvider();
        var mediador = proveedor.GetRequiredService<IMediator>();
        var textos = proveedor.GetRequiredService<IStringLocalizer<TextosBitacoraIngresos>>();
        var empresaOculta = empresasVisibles is not null;
        var empresa = empresaOculta ? textos["EmpresaNoDisponible"].Value : $"Montajes {zona}";
        var registro = new RegistroExportacionService(new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(sesion.Usuario)),
            new RegistroAccesoDatoSensibleRepository(contexto, NullLogger<RegistroAccesoDatoSensibleRepository>.Instance));

        var csv = (FileContentHttpResult)await BitacoraIngresosEndpoints.ExportarCsvAsync(
            mediador, registro, textos, CancellationToken.None, desde: dia, hasta: dia);
        var lineas = Encoding.UTF8.GetString(csv.FileContents.Span).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        lineas.Should().HaveCount(2);
        lineas[1].Split(';').Skip(3).Should().Equal("3 h 00", trabajador, empresa, $"Nave {zona}", string.Empty);

        var excel = (FileStreamHttpResult)await BitacoraIngresosEndpoints.ExportarExcelAsync(
            mediador, registro, textos, CancellationToken.None, desde: dia, hasta: dia);
        await using var flujo = excel.FileStream;
        using var libro = new XLWorkbook(flujo);
        var hoja = libro.Worksheets.Single();
        hoja.RowsUsed().Should().HaveCount(2);
        hoja.Cell(1, 8).GetString().Should().Be(textos["ExportColObservaciones"].Value);
        // De la cuarta a la octava columna: «Observaciones» va vacía y CellsUsed la omitiría.
        hoja.Row(2).Cells(4, 8).Select(c => c.GetString())
            .Should().Equal("3 h 00", trabajador, empresa, $"Nave {zona}", string.Empty);

        var pdf = (FileContentHttpResult)await BitacoraIngresosEndpoints.ExportarResumenPdfAsync(
            mediador, registro, textos, CancellationToken.None, desde: dia, hasta: dia,
            agrupar: empresaOculta ? "empresa" : "trabajador");
        using var informe = PdfDocument.Open(pdf.FileContents.ToArray());
        // Sin espacios ni saltos: el texto extraído no depende de cómo la tabla parta una línea. Con la Empresa fuera de
        // cartera el resumen se agrupa por Empresa contratista: es la agrupación que nombraría a la Empresa.
        var contenido = Regex.Replace(string.Concat(informe.GetPages().Select(p => p.Text)), @"\s+", "");
        contenido.Should().Contain((empresaOculta ? empresa : trabajador).Replace(" ", "")).And.NotContain(zonaAjena)
            .And.NotContain("Oeste").And.Contain("3h00");
        if (empresaOculta)
            contenido.Should().NotContain($"Montajes{zona}");

        await using var lectura = Runtime(sesion);
        var trazas = await lectura.RegistrosAuditoria.Where(r => r.Accion == RegistroAuditoria.AccionExportacion).ToListAsync();
        var formatos = new List<string>();
        foreach (var traza in trazas)
        {
            traza.TenantId.Should().Be(sesion.Id);
            traza.ActorRealUsuarioId.Should().Be(sesion.Usuario);
            traza.EntidadTipo.Should().Be(nameof(RegistroAcceso));
            traza.DatosDespues.Should().NotContain(zona).And.NotContain(zonaAjena).And.NotContain("Oeste");
            using var datos = JsonDocument.Parse(traza.DatosDespues!);
            datos.RootElement.GetProperty("filas").GetInt32().Should().Be(1);
            var criterios = datos.RootElement.GetProperty("criterios");
            formatos.Add(criterios.GetProperty("formato").GetString()!);
            criterios.GetProperty("desde").GetString().Should().Be(dia);
            criterios.GetProperty("hasta").GetString().Should().Be(dia);
        }
        formatos.Should().BeEquivalentTo(["csv", "xlsx", "pdf"]);
    }
}
