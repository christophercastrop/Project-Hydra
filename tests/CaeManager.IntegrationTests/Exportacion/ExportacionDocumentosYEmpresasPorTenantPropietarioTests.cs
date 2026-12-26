using System.Text.Json;
using CaeManager.Application.Auditoria;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentos;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresas;
using CaeManager.Application.Tenants.Queries.ObtenerClientesAutorizados;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.IntegrationTests.Arranque;
using CaeManager.Web.Features.Documentos;
using CaeManager.Web.Features.Empresas;
using ClosedXML.Excel;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaeManager.IntegrationTests.Exportacion;

public class ExportacionDocumentosYEmpresasPorTenantPropietarioTests
{
    [Fact]
    public async Task Los_XLSX_completos_y_de_la_vista_solo_incluyen_y_auditan_filas_del_Tenant_propietario_activo()
    {
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false);
        var a = new Datos(Guid.NewGuid(), Guid.NewGuid(), "Tipo A", ["Vista A", "Otra A"]);
        var b = new Datos(Guid.NewGuid(), Guid.NewGuid(), "Tipo B", ["Vista B", "Vista B adicional", "Otra B"]);
        await SembrarAsync(arnes.Servicios, a);
        await SembrarAsync(arnes.Servicios, b);

        foreach (var datos in new[] { a, b })
        {
            await ExportarAsync(arnes.Servicios, datos, null, datos.Empresas);
            await ExportarAsync(arnes.Servicios, datos, "Vista", datos.Vista);
        }
        await ComprobarAuditoriaAsync(arnes.Servicios, a);
        await ComprobarAuditoriaAsync(arnes.Servicios, b);
    }

    private sealed record Datos(Guid TenantId, Guid UsuarioId, string Tipo, string[] Empresas)
    {
        public string[] Vista => Empresas.Where(e => e.StartsWith("Vista", StringComparison.Ordinal)).ToArray();
    }

    private static async Task SembrarAsync(IServiceProvider servicios, Datos datos)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(datos.TenantId);
        await using var scope = servicios.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var empresas = datos.Empresas.Select(nombre => new Empresa(nombre)).ToArray();
        var tipo = new TipoDocumento(datos.Tipo, 12, true, 1, AmbitoAplicacion.Empresa, RequisitoDocumental.Si);
        db.ParametrosSistema.Add(new ParametroSistema(30, 15));
        db.Empresas.AddRange(empresas);
        db.TiposDocumento.Add(tipo);
        await db.SaveChangesAsync();

        var hoy = DiaDeNegocio.Hoy();
        foreach (var empresa in empresas)
            db.Documentos.Add(Documento.DeEmpresa(empresa.Id, tipo.Id, hoy.AddDays(-10), VigenciaDocumento.VenceEl(hoy.AddYears(1))));
        await db.SaveChangesAsync();
    }

    private static async Task ExportarAsync(IServiceProvider servicios, Datos datos, string? busqueda, string[] esperadas)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(datos.TenantId);
        await using var scope = servicios.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var tenantActual = scope.ServiceProvider.GetRequiredService<ITenantActual>();
        var registro = new RegistroExportacionService(new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(datos.UsuarioId)),
            new RegistroAccesoDatoSensibleRepository(db, NullLogger<RegistroAccesoDatoSensibleRepository>.Instance));
        var alcance = new AlcanceDatosServiceFalso();
        var empresas = new ObtenerEmpresasQueryHandler(db, alcance, new CalculoEstadoDocumentalService(db, db, db),
            db, db, db, db, new CalculoEstadoCentroService(db, db, db, db, db, db, db, db, db),
            RequisitosObligatoriosDePrueba.Servicio(db, alcance));
        var documentos = new ObtenerDocumentosQueryHandler(db, db, db, db, db, db, db, alcance, db, db);
        using var consultas = new ServiceCollection()
            .AddSingleton<IRequestHandler<ObtenerClientesAutorizadosQuery, IReadOnlyList<ClienteAutorizadoDto>>>(
                new TenantAutorizado(datos.TenantId))
            .AddSingleton<IRequestHandler<ObtenerEmpresasQuery, ResultadoPaginado<EmpresaListaDto>>>(empresas)
            .AddSingleton<IRequestHandler<ObtenerDocumentosQuery, ResultadoPaginado<DocumentoListaDto>>>(documentos)
            .BuildServiceProvider();
        var mediador = new Mediator(consultas);

        var libroEmpresas = await EmpresasEndpoints.ExportarAsync(mediador, tenantActual, registro, default, q: busqueda);
        await ComprobarLibroAsync(libroEmpresas, "Empresas", esperadas);
        var libroDocumentos = await DocumentosEndpoints.ExportarAsync(
            new DefaultHttpContext(), mediador, tenantActual, registro, default, q: busqueda);
        await ComprobarLibroAsync(libroDocumentos, "Documentos", esperadas, datos.Tipo);
    }

    private static async Task ComprobarLibroAsync(IResult resultado, string hoja, string[] esperadas, string? tipo = null)
    {
        await using var flujo = resultado.Should().BeOfType<FileStreamHttpResult>().Subject.FileStream;
        using var libro = new XLWorkbook(flujo);
        var filas = libro.Worksheet(hoja).RangeUsed()!.Rows().Skip(1).ToList();
        filas.Should().HaveCount(esperadas.Length);
        filas.Select(f => f.Cell(1).GetString()).Should().BeEquivalentTo(esperadas);
        if (tipo is not null)
            filas.Select(f => f.Cell(3).GetString()).Should().OnlyContain(nombre => nombre == tipo);
    }

    private static async Task ComprobarAuditoriaAsync(IServiceProvider servicios, Datos datos)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(datos.TenantId);
        await using var scope = servicios.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var registros = await db.RegistrosAuditoria.AsNoTracking()
            .Where(r => r.Accion == RegistroAuditoria.AccionExportacion).ToListAsync();
        registros.Should().HaveCount(4).And.OnlyContain(r =>
            r.TenantId == datos.TenantId && r.ActorRealUsuarioId == datos.UsuarioId);
        foreach (var entidad in new[] { nameof(Empresa), nameof(Documento) })
        {
            var recuentos = registros.Where(r => r.EntidadTipo == entidad).Select(r =>
            {
                using var json = JsonDocument.Parse(r.DatosDespues!);
                var criterios = json.RootElement.GetProperty("criterios");
                var filtro = criterios.TryGetProperty("busqueda", out var valor) ? valor.GetString() : null;
                return (Filtro: filtro, Filas: json.RootElement.GetProperty("filas").GetInt32());
            });
            recuentos.Should().BeEquivalentTo(new (string? Filtro, int Filas)[]
            {
                (null, datos.Empresas.Length), ("true", datos.Vista.Length)
            });
        }
    }

    private sealed class TenantAutorizado(Guid tenantId)
        : IRequestHandler<ObtenerClientesAutorizadosQuery, IReadOnlyList<ClienteAutorizadoDto>>
    {
        public Task<IReadOnlyList<ClienteAutorizadoDto>> Handle(
            ObtenerClientesAutorizadosQuery request, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ClienteAutorizadoDto>>(
                [new ClienteAutorizadoDto(tenantId, "Tenant propietario", EsOrigen: true, EsGestionadoPorOperacion: false)]);
    }
}
