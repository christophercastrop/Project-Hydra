using CaeManager.Domain.Common;
using CaeManager.Application.Comunicaciones.Queries.ObtenerSugerenciaVisitaCorreo;
using CaeManager.Application.Comunicaciones.Queries.ObtenerSugerenciasVisitaCorreoPendientes;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Comunicaciones;

/// <summary>Fase F: fuente de "visita sorpresa" para la Bandeja del gestor.</summary>
public class ObtenerSugerenciasVisitaCorreoPendientesQueryTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();
    private Guid _clienteEmpresarialId;
    private Guid _centroVisibleId;
    private Guid _centroAjenoId;

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();

        var cliente = Empresa.CrearComoCliente("Cliente Sugerencia S.L.", "B12345674", false, null, null);
        var empresa = new Empresa("Empresa Sugerencia S.L.", "B87654323");
        contexto.Empresas.Add(cliente);
        contexto.Empresas.Add(empresa);
        await contexto.SaveChangesAsync();

        var centroVisible = new Centro(cliente.Id, empresa.Id, "Centro visible");
        var centroAjeno = new Centro(cliente.Id, empresa.Id, "Centro ajeno a la cartera");
        contexto.Centros.AddRange(centroVisible, centroAjeno);
        await contexto.SaveChangesAsync();

        _centroVisibleId = centroVisible.Id;
        _centroAjenoId = centroAjeno.Id;
        _clienteEmpresarialId = cliente.Id;
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    private async Task<SugerenciaVisitaCorreo> SembrarSugerenciaAsync(
        Guid? centroId, bool resuelta, CanalConversacion canal = CanalConversacion.Correo,
        ConexionIntegracion? conexion = null, Guid? conexionInexistenteId = null)
    {
        await using var contexto = CrearContexto();

        var conversacion = canal == CanalConversacion.WhatsApp
            ? Conversacion.CrearWhatsApp("+34600000000", conexion!.Id, clienteId: _clienteEmpresarialId, ejecutivoId: null)
            : new Conversacion("Solicitud de entrada", clienteId: _clienteEmpresarialId);
        if (conexion is not null) contexto.ConexionesIntegracion.Add(conexion);
        if (canal == CanalConversacion.Correo && (conexion?.Id ?? conexionInexistenteId) is { } conexionId)
            conversacion.AsociarConexion(conexionId, "solicitud-de-entrada");
        contexto.Conversaciones.Add(conversacion);
        await contexto.SaveChangesAsync();

        var mensaje = conversacion.AgregarMensaje(DireccionMensaje.Entrante, canal, "cliente@ejemplo.com", "Necesitamos entrar mañana");
        await contexto.SaveChangesAsync();

        var inicio = DiaDeNegocio.Hoy().AddDays(1);
        var sugerencia = new SugerenciaVisitaCorreo(mensaje.Id, centroId, inicio, inicio.AddDays(1), "Pide entrar mañana", 90, 90, 90);
        if (resuelta) sugerencia.Resolver(ResolucionSugerencia.Descartada);
        contexto.SugerenciasVisitaCorreo.Add(sugerencia);
        await contexto.SaveChangesAsync();

        return sugerencia;
    }

    [Fact]
    public async Task Solo_devuelve_sugerencias_sin_resolver()
    {
        var pendiente = await SembrarSugerenciaAsync(_centroVisibleId, resuelta: false);
        await SembrarSugerenciaAsync(_centroVisibleId, resuelta: true);

        await using var lectura = CrearContexto();
        var handler = CrearHandler(lectura);

        var resultado = await handler.Handle(new ObtenerSugerenciasVisitaCorreoPendientesQuery(), CancellationToken.None);

        resultado.Should().ContainSingle().Which.Id.Should().Be(pendiente.Id);
    }

    [Fact]
    public async Task Respeta_el_alcance_de_cartera_por_centro()
    {
        await SembrarSugerenciaAsync(_centroAjenoId, resuelta: false);

        await using var lectura = CrearContexto();
        var handler = CrearHandler(lectura,
            new AlcanceDatosServiceFalso(clienteIds: [_clienteEmpresarialId], centroIds: [_centroVisibleId]));

        var resultado = await handler.Handle(new ObtenerSugerenciasVisitaCorreoPendientesQuery(), CancellationToken.None);

        resultado.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_el_Centro_visible_y_buzon_compartido_la_sugerencia_exige_ver_su_Cliente_empresarial(
        bool clienteEmpresarialVisible)
    {
        var buzon = new ConexionIntegracion("compartido@ejemplo.test", "Buzón compartido");
        var sugerencia = await SembrarSugerenciaAsync(_centroVisibleId, resuelta: false, conexion: buzon);
        await using var lectura = CrearContexto();
        var alcance = new AlcanceDatosServiceFalso(
            clienteIds: clienteEmpresarialVisible ? [_clienteEmpresarialId] : [], centroIds: [_centroVisibleId]);
        var handler = CrearHandler(lectura, alcance, usuarioId: Guid.NewGuid());

        var resultado = await handler.Handle(new(), CancellationToken.None);

        Guid[] idsEsperados = clienteEmpresarialVisible ? [sugerencia.Id] : [];
        resultado.Select(s => s.Id).Should().Equal(idsEsperados);
    }

    [Fact]
    public async Task Trae_el_canal_de_la_conversacion_de_origen()
    {
        var linea = new ConexionIntegracion("+34600000000", "Línea de WhatsApp", proveedor: ProveedorIntegracion.WhatsApp);
        var whatsapp = await SembrarSugerenciaAsync(_centroVisibleId, resuelta: false, CanalConversacion.WhatsApp, linea);

        await using var lectura = CrearContexto();
        var handler = CrearHandler(lectura);

        var resultado = await handler.Handle(new ObtenerSugerenciasVisitaCorreoPendientesQuery(), CancellationToken.None);

        resultado.Should().ContainSingle(s => s.Id == whatsapp.Id).Which.Canal.Should().Be(CanalConversacion.WhatsApp);
    }

    [Fact]
    public async Task Pendientes_excluye_el_buzon_personal_ajeno_aunque_la_cartera_sea_universal()
    {
        var propietarioId = Guid.NewGuid();
        var buzon = new ConexionIntegracion("personal@ejemplo.test", "Buzón personal", gestorPropietarioId: propietarioId);
        var sugerencia = await SembrarSugerenciaAsync(_centroVisibleId, resuelta: false, conexion: buzon);
        await using var lectura = CrearContexto();
        var ajeno = CrearHandler(lectura, usuarioId: Guid.NewGuid());
        var propio = CrearHandler(lectura, usuarioId: propietarioId);

        (await ajeno.Handle(new(), CancellationToken.None)).Should().BeEmpty();
        var pendiente = (await propio.Handle(new(), CancellationToken.None)).Should().ContainSingle().Which;
        pendiente.Id.Should().Be(sugerencia.Id);
        pendiente.Resumen.Should().Be(sugerencia.Resumen);
    }

    [Fact]
    public async Task Pendientes_excluye_las_conexiones_eliminadas_o_inexistentes()
    {
        var eliminada = new ConexionIntegracion("eliminado@ejemplo.test", "Buzón eliminado");
        eliminada.MarcarComoEliminado(Guid.NewGuid());
        await SembrarSugerenciaAsync(_centroVisibleId, resuelta: false, conexion: eliminada);
        await SembrarSugerenciaAsync(_centroVisibleId, resuelta: false, conexionInexistenteId: Guid.NewGuid());
        var compartida = new ConexionIntegracion("compartido@ejemplo.test", "Buzón compartido");
        var visible = await SembrarSugerenciaAsync(_centroVisibleId, resuelta: false, conexion: compartida);

        await using var lectura = CrearContexto();
        var resultado = await CrearHandler(lectura, usuarioId: Guid.NewGuid()).Handle(new(), CancellationToken.None);

        resultado.Should().ContainSingle().Which.Id.Should().Be(visible.Id);
    }

    [Fact]
    public async Task Prellenado_devuelve_ausencia_para_el_buzon_personal_ajeno_aunque_la_cartera_sea_universal()
    {
        var buzon = new ConexionIntegracion("personal@ejemplo.test", "Buzón personal", gestorPropietarioId: Guid.NewGuid());
        var sugerencia = await SembrarSugerenciaAsync(_centroVisibleId, resuelta: false, conexion: buzon);
        await using var lectura = CrearContexto();
        var ajeno = new ObtenerSugerenciaVisitaCorreoQueryHandler(lectura,
            new AlcanceDatosServiceFalso(conexionesIntegracionAjenas: [buzon.Id]));
        var propio = new ObtenerSugerenciaVisitaCorreoQueryHandler(lectura,
            new AlcanceDatosServiceFalso(buzonesPersonalesPropios: [buzon.Id]));

        (await ajeno.Handle(new(Guid.NewGuid()), CancellationToken.None)).Should().BeNull();
        (await ajeno.Handle(new(sugerencia.Id), CancellationToken.None)).Should().BeNull();
        (await propio.Handle(new(sugerencia.Id), CancellationToken.None)).Should().Be(
            new SugerenciaVisitaPrefillDto(sugerencia.Id, _centroVisibleId,
                sugerencia.FechaInicioSugerida, sugerencia.FechaFinSugerida, sugerencia.Resumen, _clienteEmpresarialId));
    }

    [Fact]
    public async Task El_calculo_de_fondo_incluye_sugerencias_sin_Centro_sin_usar_el_alcance_de_un_usuario()
    {
        var buzon = new ConexionIntegracion("compartido@ejemplo.test", "Buzón compartido");
        var sugerencia = await SembrarSugerenciaAsync(centroId: null, resuelta: false, conexion: buzon);
        await using var lectura = CrearContexto();
        var handler = CrearHandler(lectura, new AlcanceDatosServiceFalso(centroIds: []));

        var resultado = await handler.CalcularAsync(centroIdsVisibles: null, CancellationToken.None);

        resultado.Should().ContainSingle().Which.Id.Should().Be(sugerencia.Id);
    }

    private ObtenerSugerenciasVisitaCorreoPendientesQueryHandler CrearHandler(
        CaeManagerDbContext lectura, AlcanceDatosServiceFalso? alcance = null, Guid? usuarioId = null) =>
        new(lectura, lectura, lectura, lectura, alcance ?? new(),
            new CurrentUserServiceFalso(usuarioId), new TenantActualAmbiental { TenantId = _tenant });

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
