using CaeManager.Domain.Common;
using CaeManager.Application.Comunicaciones.Queries.ObtenerBorradorPedirPrioridad;
using CaeManager.Application.Documentos.Queries.ObtenerAcreditacionesPorProveedor;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using CaeManager.Application.Alertas;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using System.Net;
using Xunit;

namespace CaeManager.IntegrationTests.Comunicaciones;

/// <summary>
/// El borrador separa las acreditaciones subidas de la documentación ausente y
/// resuelve destinatario/conexión con las mismas reglas que
/// <c>PedirPrioridadValidacionCommand</c> aplicará al enviar de verdad.
/// </summary>
public class ObtenerBorradorPedirPrioridadQueryTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();

    private Guid _clienteId;
    private Guid _centroId;
    private Guid _centroAjenoId;
    private Guid _trabajadorId;
    private Guid _tipoObligatorioId;

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();

        var cliente = Empresa.CrearComoCliente("Pedir Prioridad S.L.", "B12345674", false, null, null);
        var empresa = new Empresa("Empresa Prioridad S.L.", "B87654323");
        contexto.Empresas.Add(cliente);
        contexto.Empresas.Add(empresa);
        await contexto.SaveChangesAsync();

        var centro = new Centro(cliente.Id, empresa.Id, "Centro con pendientes");
        var centroAjeno = new Centro(cliente.Id, empresa.Id, "Centro ajeno a la cartera");
        contexto.Centros.AddRange(centro, centroAjeno);

        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Ana", "García", "77189989B");
        contexto.Trabajadores.Add(trabajador);

        var tipoObligatorio = new TipoDocumento("Apto médico", 12, true, 1, AmbitoAplicacion.Trabajador, requerido: RequisitoDocumental.Si);
        contexto.TiposDocumento.Add(tipoObligatorio);
        await contexto.SaveChangesAsync();

        contexto.Asignaciones.Add(new Asignacion(trabajador.Id, centro.Id, DiaDeNegocio.Hoy()));
        await contexto.SaveChangesAsync();

        _clienteId = cliente.Id;
        _centroId = centro.Id;
        _centroAjenoId = centroAjeno.Id;
        _trabajadorId = trabajador.Id;
        _tipoObligatorioId = tipoObligatorio.Id;
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    private ObtenerBorradorPedirPrioridadQueryHandler CrearHandler(CaeManagerDbContext contexto, AlcanceDatosServiceFalso? alcance = null)
    {
        alcance ??= new AlcanceDatosServiceFalso();
        var acreditaciones = new ObtenerAcreditacionesPorProveedorQueryHandler(
            contexto, contexto, contexto, contexto, contexto, contexto, alcance, new CurrentUserServiceFalso(rol: "GestorCae"));
        var servicios = new ServiceCollection()
            .AddSingleton<IRequestHandler<ObtenerAcreditacionesPorProveedorQuery, IReadOnlyList<ProveedorAcreditacionesDto>>>(acreditaciones)
            .BuildServiceProvider();
        return new(contexto, contexto, contexto, contexto, contexto, contexto, contexto,
            new DocumentosFaltantesService(contexto, contexto, contexto), alcance, new Mediator(servicios));
    }

    private async Task SubirAsync()
    {
        await using var contexto = CrearContexto();
        var proveedor = new ProveedorPlataformaCae($"prueba-{Guid.NewGuid():N}", "Portal de prueba");
        var canal = CanalGestionDocumental.DePlataforma(_centroId, "Acceso de prueba", proveedor.Id, null, null, null);
        var documento = Documento.DeTrabajador(
            _trabajadorId, _tipoObligatorioId, DiaDeNegocio.Hoy(), VigenciaDocumento.VenceEl(DiaDeNegocio.Hoy().AddYears(1)));
        var acreditacion = new AcreditacionDocumentoPlataforma(documento.Id, canal.Id);
        acreditacion.MarcarSubida();
        contexto.ProveedoresPlataformaCae.Add(proveedor);
        contexto.CanalesGestionDocumental.Add(canal);
        contexto.Documentos.Add(documento);
        contexto.AcreditacionesDocumentoPlataforma.Add(acreditacion);
        await contexto.SaveChangesAsync();
    }

    [Fact]
    public async Task Si_solo_hay_ausentes_se_informa_al_Gestor_CAE_sin_preparar_correo()
    {
        await using var contexto = CrearContexto();
        var resultado = await CrearHandler(contexto).Handle(new ObtenerBorradorPedirPrioridadQuery(_centroId), default);
        resultado.Error.Codigo.Should().Be("SolicitudPrioridad.SinPendientes");
        resultado.Error.Mensaje.Should().Contain("Apto médico");
    }

    [Fact]
    public async Task Sin_trabajadores_asignados_devuelve_fallo()
    {
        await using var contexto = CrearContexto();
        var handler = CrearHandler(contexto);

        var resultado = await handler.Handle(new ObtenerBorradorPedirPrioridadQuery(_centroAjenoId), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("SolicitudPrioridad.SinTrabajadores");
    }

    [Fact]
    public async Task Sin_documentos_pendientes_devuelve_fallo()
    {
        await using (var contexto = CrearContexto())
        {
            contexto.Documentos.Add(Documento.DeTrabajador(
                _trabajadorId, _tipoObligatorioId, DiaDeNegocio.Hoy(), VigenciaDocumento.VenceEl(DiaDeNegocio.Hoy().AddYears(1))));
            await contexto.SaveChangesAsync();
        }

        await using var contexto2 = CrearContexto();
        var handler = CrearHandler(contexto2);

        var resultado = await handler.Handle(new ObtenerBorradorPedirPrioridadQuery(_centroId), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("SolicitudPrioridad.SinPendientes");
    }

    [Fact]
    public async Task Con_documentos_pendientes_construye_el_borrador_con_el_total_correcto()
    {
        await SubirAsync();
        await using var contexto = CrearContexto();
        var handler = CrearHandler(contexto);

        var resultado = await handler.Handle(new ObtenerBorradorPedirPrioridadQuery(_centroId), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.TotalDocumentosPendientes.Should().Be(1);
        // El HTML del correo codifica los datos del usuario (WebUtility.HtmlEncode): se compara con el texto ya codificado.
        resultado.Valor.CuerpoHtml.Should().Contain(WebUtility.HtmlEncode("Ana García"))
            .And.Contain(WebUtility.HtmlEncode("Apto médico"));
        resultado.Valor.Asunto.Should().Contain("Centro con pendientes");
        resultado.Valor.HayConexionDisponible.Should().BeFalse();
        resultado.Valor.UltimaSolicitudEnviadaEnUtc.Should().BeNull();
    }

    [Fact]
    public async Task Resuelve_el_destinatario_desde_el_canal_de_gestion_por_correo()
    {
        await SubirAsync();
        await using (var contexto = CrearContexto())
        {
            contexto.CanalesGestionDocumental.Add(
                CanalGestionDocumental.PorEmail(_centroId, "Gestión general", "prl@centro.com", "Responsable PRL"));
            await contexto.SaveChangesAsync();
        }

        await using var contexto2 = CrearContexto();
        var resultado = await CrearHandler(contexto2).Handle(new ObtenerBorradorPedirPrioridadQuery(_centroId), CancellationToken.None);

        resultado.Valor.DestinatarioSugerido.Should().Be("prl@centro.com");
    }

    [Fact]
    public async Task Sin_canal_de_correo_usa_el_contacto_del_centro_solo_si_parece_un_email()
    {
        await SubirAsync();
        await using var contexto = CrearContexto();
        var centro = await contexto.Centros.FirstAsync(c => c.Id == _centroId);
        centro.Actualizar(centro.Nombre, centro.CodigoCentro, centro.Direccion, "no-es-un-email", centro.ContratoVigenteHasta);
        await contexto.SaveChangesAsync();

        var resultado = await CrearHandler(contexto).Handle(new ObtenerBorradorPedirPrioridadQuery(_centroId), CancellationToken.None);

        resultado.Valor.DestinatarioSugerido.Should().BeNull();
    }

    [Fact]
    public async Task Prefiere_la_conexion_especifica_del_cliente_sobre_la_del_tenant()
    {
        await SubirAsync();
        await using (var contexto = CrearContexto())
        {
            contexto.ConexionesIntegracion.Add(new ConexionIntegracion("tenant@cae.com", "Buzón del tenant"));
            contexto.ConexionesIntegracion.Add(new ConexionIntegracion("cliente@cae.com", "Buzón del cliente", _clienteId));
            await contexto.SaveChangesAsync();
        }

        await using var contexto2 = CrearContexto();
        var resultado = await CrearHandler(contexto2).Handle(new ObtenerBorradorPedirPrioridadQuery(_centroId), CancellationToken.None);

        resultado.Valor.HayConexionDisponible.Should().BeTrue();
    }

    [Fact]
    public async Task Fuera_de_la_cartera_visible_devuelve_fallo()
    {
        await using var contexto = CrearContexto();
        var handler = CrearHandler(contexto, new AlcanceDatosServiceFalso(centroIds: [_centroAjenoId]));

        var resultado = await handler.Handle(new ObtenerBorradorPedirPrioridadQuery(_centroId), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Centro.NoEncontrado");
    }

    private CaeManagerDbContext CrearContexto()
    {
        var tenantActual = new TenantActualAmbiental { TenantId = _tenant };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }
}
