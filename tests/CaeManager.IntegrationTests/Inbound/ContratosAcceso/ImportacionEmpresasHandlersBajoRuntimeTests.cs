using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.DarDeAltaEmpresaContratista;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ImportarEmpresasContratistas;
using CaeManager.Domain.Common;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Importacion;
using CaeManager.Infrastructure.Inbound.Importacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.Web.Features.Inbound.ContratosAcceso;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos;
using ClosedXML.Excel;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

public class ImportacionEmpresasHandlersBajoRuntimeTests(DosTenantsTceFixture datos) : IClassFixture<DosTenantsTceFixture>
{
    private const string Cif = "B10380194";

    [Fact]
    public async Task Importar_un_CIF_de_otro_Tenant_no_reutiliza_ni_revela_su_Empresa()
    {
        const string nombreY = "Excavaciones Ebro S.L.";
        const string nombreX = "Montajes Moncayo S.L.";
        var deY = await ImportarAsync(datos.Y, nombreY);
        deY.Creadas.Should().Be(1);
        var idY = await ComprobarEmpresaAsync(datos.Y, nombreY);
        deY.Filas.Should().ContainSingle().Which.EmpresaId.Should().Be(idY);

        var deX = await ImportarAsync(datos.X, nombreX);
        (deX.Creadas, deX.Reutilizadas, deX.Rechazadas).Should().Be((1, 0, 0));
        var idX = await ComprobarEmpresaAsync(datos.X, nombreX);
        idX.Should().NotBe(idY);
        deX.Filas.Should().ContainSingle().Which.Should().Be(
            new FilaImportadaEmpresaContratista(2, Cif, ResultadoFilaEmpresaContratista.Creada, idX, null));

        var repetida = await ImportarAsync(datos.X, "Otra razón social S.L.");
        var repetidaCsv = await ImportarAsync(datos.X, "Otra razón social S.L.", desdeCsv: true);
        repetidaCsv.Filas.Should().Equal(repetida.Filas);
        repetida.Filas.Should().ContainSingle().Which.Should().Be(
            new FilaImportadaEmpresaContratista(2, Cif, ResultadoFilaEmpresaContratista.Reutilizada, idX, null));
        (await ComprobarEmpresaAsync(datos.X, nombreX)).Should().Be(idX);
        (await ComprobarEmpresaAsync(datos.Y, nombreY)).Should().Be(idY);
    }

    private async Task<Guid> ComprobarEmpresaAsync(Tenant tenant, string nombre)
    {
        await using var contexto = datos.Runtime(tenant);
        var empresa = await contexto.Empresas.IgnoreQueryFilters().SingleAsync();
        empresa.TenantId.Should().Be(tenant.Id);
        empresa.Cif.Should().Be(Cif);
        empresa.RazonSocial.Should().Be(nombre);
        empresa.EsPropia.Should().BeFalse();
        return empresa.Id;
    }

    private async Task<InformeImportacionEmpresasContratistas> ImportarAsync(Tenant tenant, string nombre, bool desdeCsv = false)
    {
        using var libro = new XLWorkbook();
        var hoja = libro.Worksheets.Add("Empresas");
        hoja.Cell(1, 1).Value = "CIF";
        hoja.Cell(1, 2).Value = "Razón social";
        hoja.Cell(2, 1).Value = Cif;
        hoja.Cell(2, 2).Value = nombre;
        using var contenido = new MemoryStream();
        libro.SaveAs(contenido);
        contenido.Position = 0;
        var archivo = new FormFile(contenido, 0, contenido.Length, "archivo", "empresas.xlsx");

        await using var contexto = datos.Runtime(tenant);
        var usuario = datos.Administrador(tenant);
        var autorizacion = new AutorizacionInbound(usuario);
        var escritura = new AutorizacionEscrituraEfectivaFalsa();
        var servicios = new ServiceCollection();
        servicios.AddLogging();
        servicios.AddLocalization();
        servicios.AddMediatR(c => c.RegisterServicesFromAssemblyContaining<ImportarEmpresasContratistasCommand>());
        servicios.AddSingleton<IRequestHandler<DarDeAltaEmpresaContratistaCommand, Result<EmpresaContratistaDadaDeAlta>>>(
            new DarDeAltaEmpresaContratistaCommandHandler(new EmpresaRepository(contexto), contexto, autorizacion,
                contexto, contexto, new AlcanceDatosServiceFalso(), usuario));
        servicios.AddTransient<IRequestHandler<ImportarEmpresasContratistasCommand, Result<InformeImportacionEmpresasContratistas>>>(
            sp => new ImportarEmpresasContratistasCommandHandler(autorizacion, sp.GetRequiredService<ISender>(),
                new PuertaAccesoDatos(), escritura));
        await using var proveedor = servicios.BuildServiceProvider();
        if (desdeCsv)
        {
            var filas = LectorEmpresasContratistasCsv.Leer(System.Text.Encoding.UTF8.GetBytes($"CIF;Razón social\n{Cif};{nombre}"), ';');
            var resultado = await proveedor.GetRequiredService<IMediator>().Send(new ImportarEmpresasContratistasCommand(filas));
            resultado.EsExitoso.Should().BeTrue();
            return resultado.Valor!;
        }
        using var limitador = new LimitadorAnalisisImportacion(
            Options.Create(new OpcionesLimitesImportacion { AnalisisConcurrentes = 1, EsperaSegundos = 0 }));
        var respuesta = await ImportacionEmpresasContratistasEndpoints.ImportarAsync(
            archivo, new ClosedXmlLectorEmpresasContratistas(), proveedor.GetRequiredService<IMediator>(),
            new TenantActualAmbiental { TenantId = tenant.Id }, usuario, autorizacion, escritura, limitador,
            proveedor.GetRequiredService<IStringLocalizer<TextosImportacionEmpresasContratistas>>(), default);

        return respuesta.Should().BeOfType<Ok<InformeImportacionEmpresasContratistas>>().Which.Value!;
    }
}
