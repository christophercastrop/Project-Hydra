using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using CaeManager.Application.Documentos.Queries.ObtenerAcreditacionesPorProveedor;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Web.Features.Extension;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.IntegrationTests.Documentos;

/// <summary>
/// La respuesta de <c>/extension/acreditaciones-pendientes</c> se limita a los campos que consume
/// la extensión y respeta el ámbito de gestión del rol efectivo. El Usuario de Cliente puede entrar
/// con una sesión interactiva, pero su ámbito de gestión de Centros de Trabajo está vacío (REC-153).
/// El arnés sustituye la política HTTP para probar la consulta con el servicio de ámbito real y el JSON del endpoint.
/// </summary>
public class AcreditacionesPorProveedorRolClienteTests : IAsyncLifetime
{
    private const string Dni = "22334455Y";
    private const string Dominio = "portal-acreditaciones.test";
    private const string UrlCanal = "https://portal-acreditaciones.test/canal-interno";
    private const string Motivo = "Falta la firma del responsable";
    private const string NombreProveedor = "Plataforma de acreditaciones";
    private const string NombreSolapado = "Plataforma de acreditaciones solapada";
    private const string NombreClienteEmpresarial = "Cliente Portal Acreditaciones S.L.";
    private const string NombreTipoDocumento = "Apto médico portal";

    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly TenantActualAmbiental _tenantActual = new() { TenantId = Guid.NewGuid() };

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task El_listado_respeta_el_ambito_de_gestion_y_solo_expone_el_contrato_json_de_la_extension()
    {
        var usuarioPortal = await SembrarAsync();

        var comoUsuarioDeCliente = await ListarComoAsync(usuarioPortal, Roles.Cliente);
        comoUsuarioDeCliente.Should().BeEmpty("el Usuario de Cliente carece de ámbito de gestión sobre el Centro de Trabajo");

        await using var contexto = CrearContexto();
        var resultadoConsulta = await CrearHandler(contexto, usuarioPortal, Roles.Administrador).Handle(
            new ObtenerAcreditacionesPorProveedorQuery(SoloSubiblesExtension: true, IncluirDominios: true), CancellationToken.None);
        var proveedor = Assert.Single(resultadoConsulta);
        var documento = Assert.Single(Assert.Single(proveedor.Clientes).Documentos);
        var proveedorSolapado = Assert.Single(proveedor.ProveedoresSolapados!);
        documento.TrabajadorId.Should().NotBeNull();
        documento.UltimoMotivoRechazo.Should().Be(Motivo, "el Administrador del Tenant puede leer la trazabilidad interna");
        documento.UrlAccesoCanal.Should().Be(UrlCanal);

        var conAccesoTotal = await ListarComoAsync(usuarioPortal, Roles.Administrador);
        var documentoJson = Assert.Single(conAccesoTotal)!["clientes"]![0]!["documentos"]![0]!.AsObject();
        documentoJson.ContainsKey("ultimoMotivoRechazo").Should().BeFalse();
        documentoJson.ContainsKey("urlAccesoCanal").Should().BeFalse();

        var esperado = JsonNode.Parse($$"""
            [{
              "proveedorPlataformaCaeId": "{{proveedor.ProveedorPlataformaCaeId}}",
              "proveedorNombre": "{{NombreProveedor}}",
              "proveedorActivo": false,
              "dominios": ["{{Dominio}}"],
              "proveedoresSolapados": [{
                "proveedorPlataformaCaeId": "{{proveedorSolapado.ProveedorPlataformaCaeId}}",
                "nombre": "{{NombreSolapado}}",
                "dominios": ["{{Dominio}}"]
              }],
              "clientes": [{
                "clienteNombre": "{{NombreClienteEmpresarial}}",
                "documentos": [{
                  "acreditacionId": "{{documento.AcreditacionId}}",
                  "documentoId": "{{documento.DocumentoId}}",
                  "propietarioNombre": "Nora Vidal",
                  "tipoDocumentoNombre": "{{NombreTipoDocumento}}",
                  "estado": "PendienteDeSubir",
                  "centroNombre": "Centro del portal",
                  "canalNombre": "Gestión general",
                  "version": "{{documento.Version}}"
                }]
              }]
            }]
            """);
        Assert.True(JsonNode.DeepEquals(conAccesoTotal, esperado),
            $"El contrato JSON de la extensión debe coincidir con {esperado}. Respuesta: {conAccesoTotal}.");
    }

    private async Task<Guid> SembrarAsync()
    {
        Guid clienteId;
        await using (var contexto = CrearContexto())
        {
            var cliente = Empresa.CrearComoCliente(NombreClienteEmpresarial, "B10380194", false, null, null);
            var contratista = new Empresa("Contratista Acreditaciones S.L.", "B10380186");
            contexto.Empresas.AddRange(cliente, contratista);
            await contexto.SaveChangesAsync();

            var centro = new Centro(cliente.Id, contratista.Id, "Centro del portal");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();

            var proveedor = new ProveedorPlataformaCae("acreditaciones", NombreProveedor, activo: false);
            var solapado = new ProveedorPlataformaCae("acreditaciones-solapada", NombreSolapado);
            contexto.ProveedoresPlataformaCae.AddRange(proveedor, solapado);
            contexto.DominiosProveedorPlataformaCae.AddRange(
                new DominioProveedorPlataformaCae(proveedor.Id, Dominio), new DominioProveedorPlataformaCae(solapado.Id, Dominio));
            await contexto.SaveChangesAsync();

            var canal = CanalGestionDocumental.DePlataforma(centro.Id, "Gestión general", proveedor.Id, UrlCanal, null, null);
            contexto.CanalesGestionDocumental.Add(canal);

            var trabajador = Trabajador.DeEmpresa(contratista.Id, "Nora", "Vidal", Dni);
            contexto.Trabajadores.Add(trabajador);
            var tipo = new TipoDocumento(NombreTipoDocumento, 12, true, 1, AmbitoAplicacion.Trabajador);
            contexto.TiposDocumento.Add(tipo);
            await contexto.SaveChangesAsync();

            contexto.Asignaciones.Add(new Asignacion(trabajador.Id, centro.Id, new DateOnly(2026, 1, 1)));
            var documento = Documento.DeTrabajador(trabajador.Id, tipo.Id, new DateOnly(2026, 1, 1), VigenciaDocumento.VenceEl(new DateOnly(2027, 1, 1)));
            contexto.Documentos.Add(documento);
            await contexto.SaveChangesAsync();

            var acreditacion = new AcreditacionDocumentoPlataforma(documento.Id, canal.Id);
            acreditacion.CambiarEstadoAMano(EstadoAcreditacion.Rechazada, new DateOnly(2026, 1, 2), Motivo, null, null,
                new DateTime(2026, 1, 2, 10, 0, 0, DateTimeKind.Utc));
            acreditacion.ReiniciarPorRenovacionDocumento();
            contexto.AcreditacionesDocumentoPlataforma.Add(acreditacion);
            clienteId = cliente.Id;
            await contexto.SaveChangesAsync();
        }

        var usuarioPortal = Guid.NewGuid();
        await using (var contexto = CrearContexto())
        {
            contexto.Users.Add(new ApplicationUser
            {
                Id = usuarioPortal,
                UserName = $"portal-{usuarioPortal:N}@ejemplo.test",
                Email = $"portal-{usuarioPortal:N}@ejemplo.test",
                ClienteId = clienteId,
                TenantId = _tenantActual.TenantId!.Value
            });
            await contexto.SaveChangesAsync();
        }

        return usuarioPortal;
    }

    private async Task<JsonArray> ListarComoAsync(Guid usuarioId, string rol)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddAuthentication();
        builder.Services.AddAuthorization(o => o.AddPolicy(Policies.SesionOExtension, p => p.RequireAssertion(_ => true)));
        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddScoped<IMediator, Mediator>();
        builder.Services.AddScoped(_ => CrearContexto());
        builder.Services.AddScoped<IRequestHandler<ObtenerAcreditacionesPorProveedorQuery, IReadOnlyList<ProveedorAcreditacionesDto>>>(
            sp => CrearHandler(sp.GetRequiredService<CaeManagerDbContext>(), usuarioId, rol));

        await using var app = builder.Build();
        app.UseAuthorization();
        app.MapAcreditacionesPendientesEndpoints();
        await app.StartAsync();
        try
        {
            var direccion = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var clienteHttp = new HttpClient { BaseAddress = new Uri(direccion) };
            return (await clienteHttp.GetFromJsonAsync<JsonArray>("/extension/acreditaciones-pendientes"))!;
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private ObtenerAcreditacionesPorProveedorQueryHandler CrearHandler(CaeManagerDbContext contexto, Guid usuarioId, string rol)
    {
        // La misma identidad para el alcance y para el corte por rol del motivo: el usuario y el rol que se consultan.
        var usuario = new CurrentUserServiceFalso(usuarioId, rol, tenantOrigenId: _tenantActual.TenantId);
        var alcance = new AlcanceDatosService(contexto, usuario, _tenantActual, new SesionPrivilegiadaAusente());
        return new ObtenerAcreditacionesPorProveedorQueryHandler(
            contexto, contexto, contexto, contexto, contexto, contexto, alcance, usuario);
    }

    private CaeManagerDbContext CrearContexto()
    {
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(_tenantActual))
            .Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), _tenantActual);
    }
}
