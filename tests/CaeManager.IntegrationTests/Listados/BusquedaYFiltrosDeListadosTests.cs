using CaeManager.Application.Centros;
using CaeManager.Application.Centros.Queries.ObtenerCentros;
using CaeManager.Application.Centros.Queries.ObtenerEmpresasDeCentrosVisibles;
using CaeManager.Application.Documentos;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresas;
using CaeManager.Application.Subcontratas;
using CaeManager.Application.Subcontratas.Queries.ObtenerSubcontratas;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.RelacionesEmpresariales;
using CaeManager.Domain.Subcontratas;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Listados;

/// <summary>
/// Rediseño de listados, fase 1: lo que los buscadores y las pastillas de /empresas,
/// /centros y /subcontratas prometen, contra Postgres (el proveedor InMemory no valida
/// que el filtro se traduzca a SQL).
///
/// - /empresas busca por razón social o CIF (antes solo razón social).
/// - /centros busca por nombre, código, Cliente empresarial o Empresa (antes solo nombre)
///   y filtra por Empresa.
/// - /subcontratas filtra por nivel de servicio.
///
/// Cada caso lleva su control positivo: el mismo término o filtro que debe excluir algo
/// devuelve también lo que debe incluir, así un filtro que no casa con nada no pasa por bueno.
/// </summary>
public class BusquedaYFiltrosDeListadosTests : IAsyncLifetime
{
    private const string CifEmpresaNorte = "B10380186";
    private const string CifEmpresaSur = "B10380194";

    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();

    private Guid _empresaNorteId;
    private Guid _empresaSurId;
    private Guid _centroVigoId;

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();

        if (await contexto.ParametrosSistema.SingleOrDefaultAsync() is null)
            contexto.ParametrosSistema.Add(new ParametroSistema(30, 15));

        var clienteOrion = Empresa.CrearComoCliente("Orion Cliente S.L.", "B10000016", false, null, null);
        var clientePegaso = Empresa.CrearComoCliente("Pegaso Cliente S.L.", "B10000024", false, null, null);
        var empresaNorte = new Empresa("Montajes Norte S.L.", CifEmpresaNorte);
        var empresaSur = new Empresa("Limpiezas Sur S.L.", CifEmpresaSur);
        var gestionada = Empresa.CrearComoSubcontrata("Subcontrata Gestionada S.L.", "B10380236", NivelServicioSubcontrata.Gestionada.ToString());
        var supervisada = Empresa.CrearComoSubcontrata("Subcontrata Supervisada S.L.", "B10380251", NivelServicioSubcontrata.Supervisada.ToString());
        contexto.Empresas.AddRange(clienteOrion, clientePegaso, empresaNorte, empresaSur, gestionada, supervisada);
        await contexto.SaveChangesAsync();
        _empresaNorteId = empresaNorte.Id;
        _empresaSurId = empresaSur.Id;

        // «Contratada por»: la gestionada la contrata el Norte; la supervisada, el Sur (y el Norte con la relación ya cerrada).
        var relacionCerrada = RelacionEmpresarial.Crear(supervisada.Id, empresaNorte.Id, DateTime.UtcNow.AddMonths(-6));
        relacionCerrada.Cerrar(DateTime.UtcNow.AddMonths(-1));
        contexto.RelacionesEmpresariales.AddRange(
            RelacionEmpresarial.Crear(gestionada.Id, empresaNorte.Id, DateTime.UtcNow.AddMonths(-3)),
            RelacionEmpresarial.Crear(supervisada.Id, empresaSur.Id, DateTime.UtcNow.AddMonths(-3)),
            relacionCerrada);
        await contexto.SaveChangesAsync();

        // Una Empresa cuyo único Centro está dado de baja: no debe salir entre las opciones del filtro.
        var empresaEste = new Empresa("Obras Este S.L.", "B10380210");
        contexto.Empresas.Add(empresaEste);
        await contexto.SaveChangesAsync();

        var vigo = new Centro(clienteOrion.Id, empresaNorte.Id, "Almacén Vigo", "DIR-513");
        var deBaja = new Centro(clientePegaso.Id, empresaEste.Id, "Nave Teruel", "DIR-999");
        contexto.Centros.AddRange(vigo, new Centro(clientePegaso.Id, empresaSur.Id, "Planta Bilbao", "DIR-211"), deBaja);
        await contexto.SaveChangesAsync();
        _centroVigoId = vigo.Id;

        deBaja.MarcarComoEliminado(Guid.NewGuid());
        await contexto.SaveChangesAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task Empresas_busca_por_CIF_ademas_de_por_razon_social()
    {
        // El CIF entero y en minúsculas: los cuatro CIF de la siembra comparten prefijo.
        var porCif = await ObtenerEmpresasAsync(CifEmpresaNorte.ToLowerInvariant());
        var porNombre = await ObtenerEmpresasAsync("limpiezas");

        porCif.Should().Equal("Montajes Norte S.L.");
        porNombre.Should().Equal("Limpiezas Sur S.L.");
    }

    [Theory]
    [InlineData("vigo", "Almacén Vigo")]          // nombre del Centro
    [InlineData("dir-211", "Planta Bilbao")]      // código del Centro
    [InlineData("orion", "Almacén Vigo")]         // Cliente empresarial
    [InlineData("limpiezas sur", "Planta Bilbao")] // Empresa
    public async Task Centros_busca_por_nombre_codigo_Cliente_empresarial_o_Empresa(string termino, string esperado)
    {
        var resultado = await ObtenerCentrosAsync(new ObtenerCentrosQuery(termino, null));

        resultado.Should().Equal(esperado);
    }

    [Fact]
    public async Task Centros_filtra_por_Empresa()
    {
        var deNorte = await ObtenerCentrosAsync(new ObtenerCentrosQuery(null, null, EmpresaId: _empresaNorteId));
        var deSur = await ObtenerCentrosAsync(new ObtenerCentrosQuery(null, null, EmpresaId: _empresaSurId));
        var todos = await ObtenerCentrosAsync(new ObtenerCentrosQuery(null, null));

        deNorte.Should().Equal("Almacén Vigo");
        deSur.Should().Equal("Planta Bilbao");
        todos.Should().BeEquivalentTo("Almacén Vigo", "Planta Bilbao");
    }

    [Fact]
    public async Task Centros_filtra_por_Empresa_tambien_en_el_camino_con_estado()
    {
        // Ordenar por cumplimiento toma el camino que materializa antes de paginar: el filtro
        // tiene que estar aplicado antes de esa materialización, no solo en el camino en SQL.
        var deNorte = await ObtenerCentrosAsync(new ObtenerCentrosQuery(
            null, null, OrdenarPor: nameof(CentroListaDto.CumplimientoPorcentaje), EmpresaId: _empresaNorteId));

        deNorte.Should().Equal("Almacén Vigo");
    }

    /// <summary>
    /// Opciones del filtro «Empresa» de /centros: las Empresas de los Centros visibles. Ni Clientes
    /// empresariales ni Subcontratas (no trabajan como Empresa en ningún Centro), ni la Empresa de un
    /// Centro dado de baja.
    /// </summary>
    [Fact]
    public async Task Empresas_de_Centros_visibles_son_las_de_los_Centros_activos()
    {
        var opciones = await ObtenerEmpresasDeCentrosAsync(new AlcanceDatosServiceFalso());

        opciones.Should().Equal("Limpiezas Sur S.L.", "Montajes Norte S.L.");
    }

    /// <summary>
    /// Un usuario de portal (rol Cliente): alcance de gestión vacío, pero ve el Centro de Vigo. Las
    /// opciones salen de lo que ve —la Empresa de Vigo—, ni vacías (alcance de gestión) ni todas.
    /// </summary>
    [Fact]
    public async Task Empresas_de_Centros_visibles_siguen_el_alcance_de_visibilidad_y_no_el_de_gestion()
    {
        var portal = new AlcanceDatosServiceFalso(centroIds: [_centroVigoId], empresaIdsParaGestion: []);

        var opciones = await ObtenerEmpresasDeCentrosAsync(portal);

        opciones.Should().Equal("Montajes Norte S.L.");
    }

    [Theory]
    [InlineData(NivelServicioSubcontrata.Gestionada, "Subcontrata Gestionada S.L.")]
    [InlineData(NivelServicioSubcontrata.Supervisada, "Subcontrata Supervisada S.L.")]
    public async Task Subcontratas_filtra_por_nivel_de_servicio(NivelServicioSubcontrata nivel, string esperada)
    {
        var filtradas = await ObtenerSubcontratasAsync(nivel);
        var todas = await ObtenerSubcontratasAsync(new ObtenerSubcontratasQuery(null));

        filtradas.Should().Equal(esperada);
        todas.Should().BeEquivalentTo("Subcontrata Gestionada S.L.", "Subcontrata Supervisada S.L.");
    }

    /// <summary>
    /// El filtro por id es el que usa el listado para sustituir en sitio la fila recién editada en
    /// la vista rápida: con la misma pregunta que la carga de página, el filtro no altera ningún
    /// campo de la fila. Que la página haga de verdad esa misma pregunta de estado
    /// (<c>ConRecuentosPorEstado</c>) lo fija <c>EmpresasListaGen2Tests</c>, no este test.
    /// </summary>
    [Fact]
    public async Task Empresas_la_fila_pedida_por_id_es_la_misma_que_la_de_la_pagina()
    {
        var pagina = await ObtenerEmpresasAsync(new ObtenerEmpresasQuery(null, TamanoPagina: 50, ConRecuentosPorEstado: true), new AlcanceDatosServiceFalso());
        var porId = await ObtenerEmpresasAsync(new ObtenerEmpresasQuery(null, ConRecuentosPorEstado: true, EmpresaId: _empresaNorteId), new AlcanceDatosServiceFalso());

        pagina.Should().HaveCountGreaterThan(1);
        porId.Should().ContainSingle().Which.Should().BeEquivalentTo(pagina.Single(e => e.Id == _empresaNorteId));
    }

    /// <summary>El filtro por id va después del alcance: solo estrecha, nunca enseña una Empresa que el usuario no ve.</summary>
    [Fact]
    public async Task Empresas_el_filtro_por_id_no_devuelve_una_Empresa_fuera_del_alcance()
    {
        var soloNorte = new AlcanceDatosServiceFalso(empresaIds: [_empresaNorteId]);

        var fuera = await ObtenerEmpresasAsync(new ObtenerEmpresasQuery(null, ConRecuentosPorEstado: true, EmpresaId: _empresaSurId), soloNorte);
        var dentro = await ObtenerEmpresasAsync(new ObtenerEmpresasQuery(null, ConRecuentosPorEstado: true, EmpresaId: _empresaNorteId), soloNorte);

        fuera.Should().BeEmpty();
        dentro.Should().ContainSingle().Which.RazonSocial.Should().Be("Montajes Norte S.L.");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Empresas_solo_cuenta_detecciones_pendientes_dentro_del_ambito_de_gestion(
        bool conRecuentosPorEstado, bool conClientePrincipal)
    {
        await using (var contexto = CrearContexto())
        {
            var tipo = new TipoDocumento("Listado de personal", 1, true, 1, AmbitoAplicacion.Empresa, RequisitoDocumental.Si);
            contexto.TiposDocumento.Add(tipo);
            var hoy = DiaDeNegocio.Hoy();
            var anterior = Documento.DeEmpresa(_empresaNorteId, tipo.Id, hoy.AddMonths(-1), VigenciaDocumento.NoCaduca);
            var actual = Documento.DeEmpresa(_empresaNorteId, tipo.Id, hoy, VigenciaDocumento.NoCaduca);
            contexto.Documentos.AddRange(anterior, actual);
            await contexto.SaveChangesAsync();
            anterior.SustituirPor(actual, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
            var deteccionResuelta = DeteccionTrabajador.Nuevo(actual.Id, _empresaNorteId, "Persona", "Revisada", "77189989B");
            deteccionResuelta.Resolver("Descartada");
            contexto.DeteccionesTrabajador.AddRange(
                deteccionResuelta,
                DeteccionTrabajador.Nuevo(anterior.Id, _empresaNorteId, "Persona", "Anterior", "99999999R"),
                DeteccionTrabajador.Nuevo(actual.Id, _empresaNorteId, "Persona", "Actual", "12345678Z"));
            await contexto.SaveChangesAsync();
        }

        var consulta = new ObtenerEmpresasQuery(
            null, ConRecuentosPorEstado: conRecuentosPorEstado, ConClientePrincipal: conClientePrincipal);
        var portal = new AlcanceDatosServiceFalso(empresaIds: [_empresaNorteId], empresaIdsParaGestion: [], ladoDeGestion: false);
        var carteraDeGestion = new AlcanceDatosServiceFalso(empresaIds: [_empresaNorteId]);

        var paraPortal = (await ObtenerEmpresasAsync(consulta, portal)).Should().ContainSingle().Which;
        paraPortal.Id.Should().Be(_empresaNorteId);
        paraPortal.DeteccionesPendientes.Should().BeNull("el recuento solo aplica a las Empresas dentro del ámbito de gestión del usuario");

        var paraGestion = (await ObtenerEmpresasAsync(consulta, carteraDeGestion)).Should().ContainSingle().Which;
        paraGestion.Id.Should().Be(_empresaNorteId);
        paraGestion.DeteccionesPendientes.Should().Be(1);
    }

    private async Task<IReadOnlyList<EmpresaListaDto>> ObtenerEmpresasAsync(ObtenerEmpresasQuery consulta, AlcanceDatosServiceFalso alcance)
    {
        await using var contexto = CrearContexto();
        var handler = new ObtenerEmpresasQueryHandler(
            contexto, alcance,
            new CalculoEstadoDocumentalService(contexto, contexto, contexto),
            contexto, contexto, contexto, contexto,
            new CalculoEstadoCentroService(contexto, contexto, contexto, contexto, contexto, contexto, contexto, contexto, contexto), RequisitosObligatoriosDePrueba.Servicio(contexto, alcance));

        return (await handler.Handle(consulta, CancellationToken.None)).Elementos.ToList();
    }

    private async Task<IReadOnlyList<string>> ObtenerEmpresasAsync(string busqueda)
    {
        await using var contexto = CrearContexto();
        var handler = new ObtenerEmpresasQueryHandler(
            contexto, new AlcanceDatosServiceFalso(),
            new CalculoEstadoDocumentalService(contexto, contexto, contexto),
            contexto, contexto, contexto, contexto,
            new CalculoEstadoCentroService(contexto, contexto, contexto, contexto, contexto, contexto, contexto, contexto, contexto), RequisitosObligatoriosDePrueba.Servicio(contexto));

        var resultado = await handler.Handle(new ObtenerEmpresasQuery(busqueda, TamanoPagina: 50), CancellationToken.None);
        return resultado.Elementos.Select(e => e.RazonSocial).ToList();
    }

    private async Task<IReadOnlyList<string>> ObtenerCentrosAsync(ObtenerCentrosQuery consulta)
    {
        await using var contexto = CrearContexto();
        var handler = new ObtenerCentrosQueryHandler(
            contexto, contexto, new AlcanceDatosServiceFalso(),
            new CalculoEstadoCentroService(contexto, contexto, contexto, contexto, contexto, contexto, contexto, contexto, contexto), new CaeManager.Application.EstadoMaterializado.LectorEstadoCentros(contexto), CaeManager.IntegrationTests.PoliticaNotaInternaPruebas.Con("GestorCae"));

        var resultado = await handler.Handle(consulta, CancellationToken.None);
        return resultado.Elementos.Select(c => c.Nombre).ToList();
    }

    private async Task<IReadOnlyList<string>> ObtenerEmpresasDeCentrosAsync(AlcanceDatosServiceFalso alcance)
    {
        await using var contexto = CrearContexto();
        var handler = new ObtenerEmpresasDeCentrosVisiblesQueryHandler(contexto, contexto, alcance);

        var resultado = await handler.Handle(new ObtenerEmpresasDeCentrosVisiblesQuery(), CancellationToken.None);
        return resultado.Select(e => e.RazonSocial).ToList();
    }

    [Fact]
    public async Task Subcontratas_filtra_por_Empresa_contratante_con_relacion_vigente()
    {
        var delNorte = await ObtenerSubcontratasAsync(new ObtenerSubcontratasQuery(null, ContratadaPorEmpresaId: _empresaNorteId));
        var delSur = await ObtenerSubcontratasAsync(new ObtenerSubcontratasQuery(null, ContratadaPorEmpresaId: _empresaSurId));

        delNorte.Should().Equal("Subcontrata Gestionada S.L."); // la relación del Norte con la supervisada está cerrada
        delSur.Should().Equal("Subcontrata Supervisada S.L.");
    }

    [Theory]
    [InlineData("ContratadaPor", false, "Subcontrata Supervisada S.L.", "Subcontrata Gestionada S.L.")]
    [InlineData("ContratadaPor", true, "Subcontrata Gestionada S.L.", "Subcontrata Supervisada S.L.")]
    [InlineData("NivelServicio", false, "Subcontrata Gestionada S.L.", "Subcontrata Supervisada S.L.")]
    [InlineData("NivelServicio", true, "Subcontrata Supervisada S.L.", "Subcontrata Gestionada S.L.")]
    [InlineData("CumplimientoPorcentaje", false, "Subcontrata Gestionada S.L.", "Subcontrata Supervisada S.L.")]
    [InlineData("CumplimientoPorcentaje", true, "Subcontrata Gestionada S.L.", "Subcontrata Supervisada S.L.")]
    public async Task Subcontratas_ordena_por_las_columnas_de_la_maqueta(string columna, bool descendente, string primera, string segunda)
    {
        // «Limpiezas Sur» ordena antes que «Montajes Norte»: por «Contratada por» la supervisada va primero. Sin cumplimiento
        // (ningún requisito exigido) las dos van al final y conservan el orden por razón social.
        var orden = await ObtenerSubcontratasAsync(new ObtenerSubcontratasQuery(null, OrdenarPor: columna, Descendente: descendente));

        orden.Should().Equal(primera, segunda);
    }

    [Fact]
    public async Task Filtrar_por_Contratada_por_no_revela_Empresas_fuera_del_alcance_de_visibilidad()
    {
        await using var contexto = CrearContexto();
        var alcance = new AlcanceDatosServiceFalso(empresaIds: [_empresaSurId]);
        var servicio = new CalculoEstadoSubcontrataService(contexto, contexto, contexto, contexto, contexto, contexto, alcance, contexto, contexto);
        var handler = new ObtenerSubcontratasQueryHandler(contexto, alcance, servicio, contexto, new CalculoEstadoDocumentalService(contexto, contexto, contexto), RequisitosObligatoriosDePrueba.Servicio(contexto, alcance));

        var delNorte = await handler.Handle(new ObtenerSubcontratasQuery(null, ContratadaPorEmpresaId: _empresaNorteId), CancellationToken.None);
        var delSur = await handler.Handle(new ObtenerSubcontratasQuery(null, ContratadaPorEmpresaId: _empresaSurId), CancellationToken.None);

        delNorte.Elementos.Should().BeEmpty("el Norte no está en el alcance de Empresas de quien consulta");
        delSur.Elementos.Select(s => s.RazonSocial).Should().Equal("Subcontrata Supervisada S.L.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Subcontratas_sin_contratante_van_al_final_al_ordenar_por_Contratada_por_en_los_dos_sentidos(bool descendente)
    {
        await using (var contexto = CrearContexto())
        {
            contexto.Empresas.Add(Empresa.CrearComoSubcontrata("Subcontrata Sin Contratante S.L.", "B10380277", NivelServicioSubcontrata.Gestionada.ToString()));
            await contexto.SaveChangesAsync();
        }

        var orden = await ObtenerSubcontratasAsync(new ObtenerSubcontratasQuery(null, OrdenarPor: "ContratadaPor", Descendente: descendente));

        orden.Should().HaveCount(3);
        orden.Last().Should().Be("Subcontrata Sin Contratante S.L.");
    }

    private async Task<IReadOnlyList<string>> ObtenerSubcontratasAsync(NivelServicioSubcontrata? nivel) =>
        await ObtenerSubcontratasAsync(new ObtenerSubcontratasQuery(null, NivelServicio: nivel));

    private async Task<IReadOnlyList<string>> ObtenerSubcontratasAsync(ObtenerSubcontratasQuery consulta)
    {
        await using var contexto = CrearContexto();
        var alcance = new AlcanceDatosServiceFalso();
        var servicio = new CalculoEstadoSubcontrataService(contexto, contexto, contexto, contexto, contexto, contexto, alcance, contexto, contexto);
        var handler = new ObtenerSubcontratasQueryHandler(contexto, alcance, servicio, contexto, new CalculoEstadoDocumentalService(contexto, contexto, contexto), RequisitosObligatoriosDePrueba.Servicio(contexto, alcance));

        var resultado = await handler.Handle(consulta, CancellationToken.None);
        return resultado.Elementos.Select(s => s.RazonSocial).ToList();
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
