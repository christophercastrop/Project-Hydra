using CaeManager.Application.BusquedaGlobal.Queries.BuscarGlobal;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.BusquedaGlobal;

/// <summary>
/// El buscador global (Ctrl/Cmd+K) tiene que respetar la cartera asignada, no
/// solo el tenant. Antes de esta corrección un Gestor CAE veía por Ctrl+K
/// razones sociales, nombres y DNI de toda la organización aunque el listado
/// al que aterrizaba después sí estuviera acotado — brecha reportada por el
/// usuario (2026-08-13).
///
/// Todas las entidades del escenario comparten el prefijo "Zeta" en el nombre
/// para que un único término de búsqueda alcance las cinco categorías a la vez
/// y ninguna quede sin comprobar por accidente.
/// </summary>
public class BuscarGlobalAlcanceTests : IAsyncLifetime
{
    private const string Termino = "Zeta";

    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();

    private Guid _clienteEnCartera;
    private Guid _clienteFueraDeCartera;
    private Guid _empresaEnCartera;
    private Guid _empresaFueraDeCartera;
    private Guid _subcontrataEnCartera;
    private Guid _subcontrataFueraDeCartera;
    private Guid _centroEnCartera;
    private Guid _centroFueraDeCartera;
    private Guid _trabajadorEnCartera;
    private Guid _trabajadorFueraDeCartera;

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();

        // F3c: las tres categorías del buscador viven en la MISMA tabla
        // Empresas — "Cliente" es EsCritico != null y "Subcontrata" es
        // NivelServicio != null, los mismos discriminadores que usan
        // ObtenerClientesQuery/ObtenerSubcontratasQuery. Antes de F3c estas
        // filas se sembraban en las tablas legacy, así que el test no podía
        // observar el solape entre categorías que la producción ya tenía
        // desde F3b.
        var clienteMio = Empresa.CrearComoCliente(
            "Zeta Cliente Propio S.L.", "B12345674", esCritico: false, notas: null, ejecutivoUsuarioId: null);
        var clienteAjeno = Empresa.CrearComoCliente(
            "Zeta Cliente Ajeno S.L.", "B87654323", esCritico: false, notas: null, ejecutivoUsuarioId: null);

        var empresaMia = new Empresa("Zeta Empresa Propia S.L.");
        var empresaAjena = new Empresa("Zeta Empresa Ajena S.L.");

        var subcontrataMia = Empresa.CrearComoSubcontrata("Zeta Subcontrata Propia S.L.", null, "Gestionada");
        var subcontrataAjena = Empresa.CrearComoSubcontrata("Zeta Subcontrata Ajena S.L.", null, "Gestionada");

        contexto.Empresas.AddRange(clienteMio, clienteAjeno, empresaMia, empresaAjena, subcontrataMia, subcontrataAjena);

        await contexto.SaveChangesAsync();

        // El Centro se ancla a empresaMia/empresaAjena y no a clienteMio: el
        // buscador global acota Centro por su propio Id de cartera, no por el
        // del cliente, así que el ancla concreta no cambia lo que se mide.
        var centroMio = new Centro(empresaMia.Id, empresaMia.Id, "Zeta Centro Propio");
        var centroAjeno = new Centro(empresaAjena.Id, empresaAjena.Id, "Zeta Centro Ajeno");
        contexto.Centros.AddRange(centroMio, centroAjeno);

        var trabajadorMio = Trabajador.DeEmpresa(empresaMia.Id, "Zeta", "Propio", "12345678Z");
        var trabajadorAjeno = Trabajador.DeEmpresa(empresaAjena.Id, "Zeta", "Ajeno", "87654321X");
        contexto.Trabajadores.AddRange(trabajadorMio, trabajadorAjeno);

        await contexto.SaveChangesAsync();

        _clienteEnCartera = clienteMio.Id;
        _clienteFueraDeCartera = clienteAjeno.Id;
        _empresaEnCartera = empresaMia.Id;
        _empresaFueraDeCartera = empresaAjena.Id;
        _subcontrataEnCartera = subcontrataMia.Id;
        _subcontrataFueraDeCartera = subcontrataAjena.Id;
        _centroEnCartera = centroMio.Id;
        _centroFueraDeCartera = centroAjeno.Id;
        _trabajadorEnCartera = trabajadorMio.Id;
        _trabajadorFueraDeCartera = trabajadorAjeno.Id;
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task Un_gestor_con_cartera_no_ve_por_el_buscador_nada_de_fuera_de_ella()
    {
        var resultado = await BuscarAsync(new AlcanceDatosServiceFalso(
            clienteIds: [_clienteEnCartera],
            centroIds: [_centroEnCartera],
            empresaIds: [_empresaEnCartera],
            subcontrataIds: [_subcontrataEnCartera],
            trabajadorIds: [_trabajadorEnCartera]));

        // Empresa es una sola categoría (P41d, 2026-09-18): Cliente y
        // Subcontrata son papeles, no categorías separadas del buscador.
        resultado.Empresas.Select(e => e.Id).Should().BeEquivalentTo([_clienteEnCartera, _empresaEnCartera, _subcontrataEnCartera]);
        resultado.Centros.Should().ContainSingle().Which.Id.Should().Be(_centroEnCartera);
        resultado.Trabajadores.Should().ContainSingle().Which.Id.Should().Be(_trabajadorEnCartera);

        // Control positivo del hallazgo de Codex (2026-09-18): cada fila
        // enlaza a un listado donde SIGUE siendo visible con este mismo
        // alcance — nunca todas a /empresas, cuyo alcance
        // (ObtenerEmpresaIdsVisiblesAsync) deriva de las contratistas de la
        // cartera de Clientes y no tiene por qué incluir al Cliente mismo.
        resultado.Empresas.Single(e => e.Id == _clienteEnCartera).UrlDestino.Should().StartWith("/clientes?q=");
        resultado.Empresas.Single(e => e.Id == _empresaEnCartera).UrlDestino.Should().StartWith("/empresas?q=");
        resultado.Empresas.Single(e => e.Id == _subcontrataEnCartera).UrlDestino.Should().StartWith("/subcontratas?q=");

        var todosLosIds = resultado.Empresas
            .Concat(resultado.Centros).Concat(resultado.Trabajadores)
            .Select(i => i.Id);

        todosLosIds.Should().NotContain(new[]
        {
            _clienteFueraDeCartera, _empresaFueraDeCartera, _subcontrataFueraDeCartera,
            _centroFueraDeCartera, _trabajadorFueraDeCartera
        });
    }

    [Fact]
    public async Task Una_cartera_vacia_no_devuelve_nada()
    {
        // Contrato de IAlcanceDatosService: lista vacía ≠ null. Es un usuario
        // con cartera todavía sin asignar, no un administrador.
        var resultado = await BuscarAsync(new AlcanceDatosServiceFalso(
            clienteIds: [], centroIds: [], empresaIds: [], subcontrataIds: [], trabajadorIds: []));

        resultado.TieneResultados.Should().BeFalse();
    }

    /// <summary>
    /// Control positivo de P41d (2026-09-18, decisión del propietario): antes
    /// de la corrección, una Empresa con papel de Cliente y de Subcontrata a
    /// la vez salía en tres filas distintas (Cliente/Empresa/Subcontrata) del
    /// mismo resultado — el mismo Id repetido. Este test siembra esa Empresa
    /// exacta (EsCritico y NivelServicio, los dos, en la misma fila) y falla
    /// si el Id aparece más de una vez.
    /// </summary>
    [Fact]
    public async Task Una_empresa_con_varios_papeles_no_sale_duplicada()
    {
        await using var contexto = CrearContexto();

        var clienteYSubcontrata = Empresa.CrearComoCliente(
            "Zeta Doble Papel S.L.", cif: "", esCritico: false, notas: null, ejecutivoUsuarioId: null);
        clienteYSubcontrata.CambiarNivelServicioComoSubcontrata("Gestionada");

        contexto.Empresas.Add(clienteYSubcontrata);
        await contexto.SaveChangesAsync();

        var resultado = await BuscarAsync(new AlcanceDatosServiceFalso());

        var filasDelDoblePapel = resultado.Empresas.Where(e => e.Id == clienteYSubcontrata.Id).ToList();

        filasDelDoblePapel.Should().ContainSingle("una Empresa con varios papeles contextuales sigue siendo una sola Empresa");

        // El DTO de Application lleva los papeles en bruto (micro-formato
        // CSV) — la traducción a etiqueta canónica ("Cliente empresarial ·
        // Subcontrata") es de la capa Web (BuscadorGlobal.razor.cs), no de
        // este handler.
        filasDelDoblePapel.Single().Subtitulo.Should().Be("Cliente,Subcontrata");

        // El destino prioriza el papel con listado propio y filtro de
        // cartera ya probado (Cliente antes que Subcontrata) — nunca
        // /empresas, que es el enlace que Codex encontró roto para un
        // Cliente fuera del alcance de ObtenerEmpresaIdsVisiblesAsync.
        filasDelDoblePapel.Single().UrlDestino.Should().StartWith("/clientes?q=");
    }

    [Fact]
    public async Task Sin_restriccion_de_cartera_se_sigue_viendo_todo()
    {
        var resultado = await BuscarAsync(new AlcanceDatosServiceFalso());

        // Las seis filas sembradas (dos Cliente, dos Empresa "plana", dos
        // Subcontrata) son Empresas distintas sin papeles compartidos, así
        // que aparecen todas — pero como una sola categoría "Empresas"
        // (P41d, 2026-09-18): Cliente y Subcontrata son papeles dentro de una
        // Relación Empresarial, no tipos de Empresa ni categorías separadas
        // del buscador.
        resultado.Empresas.Should().HaveCount(5); // recortado por LimitePorCategoria (6 sembradas, límite 5)
        resultado.Empresas.Select(e => e.Id).Should().OnlyHaveUniqueItems();
        resultado.Centros.Should().HaveCount(2);
        resultado.Trabajadores.Should().HaveCount(2);
    }

    /// <summary>
    /// Nombre completo en los dos órdenes, sin acentos y con espacios de más. Hay tres «María López»: una en la cartera,
    /// otra del mismo Tenant fuera de ella y otra de otro Tenant.
    /// </summary>
    [Theory]
    [InlineData("maria lopez")]
    [InlineData("lopez maria")]
    [InlineData("  LÓPEZ   maría ")]
    public async Task Por_nombre_completo_encuentra_a_la_persona_en_los_dos_ordenes_y_solo_dentro_del_alcance(string termino)
    {
        var (enCartera, fueraDeCartera, deOtroTenant) = await SembrarMariasAsync();

        var conCartera = await BuscarAsync(CarteraConTrabajador(enCartera.TrabajadorId), termino);
        conCartera.Trabajadores.Select(t => t.Id).Should().Equal(enCartera.TrabajadorId);
        conCartera.Trabajadores.Single().Titulo.Should().Be("María López");

        // Control positivo: el término casa también con la de fuera de la cartera; la de otro Tenant no sale nunca.
        var sinRestriccion = await BuscarAsync(new AlcanceDatosServiceFalso(), termino);
        sinRestriccion.Trabajadores.Select(t => t.Id).Should().BeEquivalentTo([enCartera.TrabajadorId, fueraDeCartera.TrabajadorId]);

        var desdeElOtroTenant = await BuscarAsync(new AlcanceDatosServiceFalso(), termino, _otroTenant);
        desdeElOtroTenant.Trabajadores.Select(t => t.Id).Should().Equal([deOtroTenant.TrabajadorId],
            "control positivo: la de otro Tenant existe y el término casa con ella");
    }

    [Theory]
    [InlineData("maria zeta")] // cada palabra existe, en personas distintas
    [InlineData("mari_ lopez")]
    [InlineData("% lopez")]
    public async Task Por_nombre_completo_exige_todas_las_palabras_y_los_comodines_son_texto(string termino)
    {
        await SembrarMariasAsync();

        (await BuscarAsync(new AlcanceDatosServiceFalso(), termino)).Trabajadores.Should().BeEmpty();
    }

    /// <summary>Los Documentos se buscan por su Tipo, también sin acentos; el nombre de la persona no los trae.</summary>
    [Fact]
    public async Task Los_Documentos_se_encuentran_por_su_Tipo_sin_acentos_y_solo_dentro_del_alcance()
    {
        var (enCartera, fueraDeCartera, deOtroTenant) = await SembrarMariasAsync();
        const string termino = "formacion maria lopez";

        (await BuscarAsync(CarteraConTrabajador(enCartera.TrabajadorId), termino)).Documentos.Select(d => d.Id)
            .Should().Equal(enCartera.DocumentoId);
        (await BuscarAsync(new AlcanceDatosServiceFalso(), termino)).Documentos.Select(d => d.Id)
            .Should().BeEquivalentTo([enCartera.DocumentoId, fueraDeCartera.DocumentoId]);
        (await BuscarAsync(new AlcanceDatosServiceFalso(), termino, _otroTenant)).Documentos.Select(d => d.Id)
            .Should().Equal(deOtroTenant.DocumentoId);

        (await BuscarAsync(new AlcanceDatosServiceFalso(), "lopez maria")).Documentos.Should().BeEmpty();
    }

    /// <summary>Empresas y Centros: el término entero, sin acentos, con el alcance de siempre.</summary>
    [Fact]
    public async Task Empresas_y_Centros_se_encuentran_sin_acentos_y_solo_dentro_del_alcance()
    {
        Guid empresaPropia, centroPropio, cliente, subcontrata;
        await using (var contexto = CrearContexto())
        {
            var propia = new Empresa("Instalación Cáceres Propia S.L.");
            var ajena = new Empresa("Instalación Cáceres Ajena S.L.");
            var comoCliente = Empresa.CrearComoCliente(
                "Instalación Cáceres Cliente S.L.", cif: "", esCritico: false, notas: null, ejecutivoUsuarioId: null);
            var comoSubcontrata = Empresa.CrearComoSubcontrata("Instalación Cáceres Subcontrata S.L.", null, "Gestionada");
            contexto.Empresas.AddRange(propia, ajena, comoCliente, comoSubcontrata);
            await contexto.SaveChangesAsync();

            var centro = new Centro(propia.Id, propia.Id, "Instalación Cáceres Centro");
            contexto.Centros.AddRange(centro, new Centro(ajena.Id, ajena.Id, "Instalación Cáceres Centro ajeno"));
            await contexto.SaveChangesAsync();
            (empresaPropia, centroPropio, cliente, subcontrata) = (propia.Id, centro.Id, comoCliente.Id, comoSubcontrata.Id);
        }

        const string termino = "INSTALACION caceres";
        var conCartera = await BuscarAsync(new AlcanceDatosServiceFalso(
            clienteIds: [cliente], centroIds: [centroPropio], empresaIds: [empresaPropia],
            subcontrataIds: [subcontrata], trabajadorIds: []), termino);

        conCartera.Empresas.Select(e => e.Id).Should().BeEquivalentTo([empresaPropia, cliente, subcontrata]);
        conCartera.Centros.Select(c => c.Id).Should().Equal(centroPropio);

        var sinRestriccion = await BuscarAsync(new AlcanceDatosServiceFalso(), termino);
        sinRestriccion.Empresas.Should().HaveCount(4, "control positivo: el término casa también con la Empresa de fuera");
        sinRestriccion.Centros.Should().HaveCount(2);

        (await BuscarAsync(new AlcanceDatosServiceFalso(), termino, _otroTenant)).TieneResultados.Should().BeFalse("son de otro Tenant");
    }

    private readonly Guid _otroTenant = Guid.NewGuid();

    private static AlcanceDatosServiceFalso CarteraConTrabajador(Guid trabajadorId) => new(
        clienteIds: [], centroIds: [], empresaIds: [], subcontrataIds: [], trabajadorIds: [trabajadorId], vehiculoIds: []);

    private sealed record MariaSembrada(Guid TrabajadorId, Guid DocumentoId);

    private async Task<(MariaSembrada EnCartera, MariaSembrada FueraDeCartera, MariaSembrada DeOtroTenant)> SembrarMariasAsync()
    {
        var propias = await SembrarMariasDeAsync(_tenant, "10000000Z", "10000001S");
        var ajenas = await SembrarMariasDeAsync(_otroTenant, "10000000Z");
        return (propias[0], propias[1], ajenas[0]);
    }

    private async Task<List<MariaSembrada>> SembrarMariasDeAsync(Guid tenant, params string[] dnis)
    {
        await using var contexto = CrearContexto(tenant);
        var empresa = new Empresa("Montajes Ebro S.L.");
        var tipo = new TipoDocumento("Formación María López", null, aplicaVencimientoAutomatico: false, 1, AmbitoAplicacion.Trabajador);
        contexto.Empresas.Add(empresa);
        contexto.TiposDocumento.Add(tipo);
        await contexto.SaveChangesAsync();

        var trabajadores = dnis.Select(dni => Trabajador.DeEmpresa(empresa.Id, "María", "López", dni)).ToList();
        contexto.Trabajadores.AddRange(trabajadores);
        await contexto.SaveChangesAsync();

        var documentos = trabajadores
            .Select(t => Documento.DeTrabajador(t.Id, tipo.Id, new DateOnly(2026, 1, 1), VigenciaDocumento.NoCaduca)).ToList();
        contexto.Documentos.AddRange(documentos);
        await contexto.SaveChangesAsync();

        return [.. trabajadores.Zip(documentos, (t, d) => new MariaSembrada(t.Id, d.Id))];
    }

    private async Task<ResultadoBusquedaGlobalDto> BuscarAsync(
        AlcanceDatosServiceFalso alcance, string termino = Termino, Guid? tenant = null)
    {
        await using var contexto = CrearContexto(tenant);
        var handler = new BuscarGlobalQueryHandler(contexto, contexto, contexto, contexto, contexto, contexto, contexto, alcance, new MediadorSinEstadoDocumental(), CaeManager.IntegrationTests.PoliticaNotaInternaPruebas.Con("GestorCae"));

        return await handler.Handle(new BuscarGlobalQuery(termino), CancellationToken.None);
    }

    private CaeManagerDbContext CrearContexto(Guid? tenant = null)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = tenant ?? _tenant };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }
}
