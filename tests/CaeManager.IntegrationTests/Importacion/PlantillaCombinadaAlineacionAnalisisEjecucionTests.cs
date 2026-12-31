using CaeManager.Application.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.Importacion;
using CaeManager.Application.Importacion.Commands.EjecutarImportacionCombinada;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.RelacionesEmpresariales;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Importacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using ClosedXML.Excel;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Importacion;

/// <summary>
/// Mismo contrato que <see cref="PlantillaClientesAlineacionAnalisisEjecucionTests"/>,
/// ahora sobre la Plantilla Combinada: lo que el ANÁLISIS
/// (<see cref="ClosedXmlPlantillaCombinadaService.AnalizarAsync"/>) promete al
/// usuario en el paso 2 tiene que ser exactamente lo que la ESCRITURA
/// (<see cref="EjecutarImportacionCombinadaCommandHandler"/>) hace al
/// confirmar. Cada test ejecuta los dos lados contra la misma base PostgreSQL
/// real y los compara — la propiedad que un test que solo mire un lado no
/// puede observar.
///
/// El desajuste que motiva estos tests: los dos lados usaban criterios
/// distintos para decidir qué Empresa es un <b>Cliente empresarial</b>. El
/// análisis usa <c>EsCritico != null</c> (el marcador de fila ex-Cliente, F3
/// § 2); la escritura sembraba su índice por razón social solo desde las
/// Empresas con <c>Cif != null</c>. Un Cliente empresarial sin CIF cae en la
/// diferencia entre ambos conjuntos.
/// </summary>
public class PlantillaCombinadaAlineacionAnalisisEjecucionTests : IAsyncLifetime
{
    private const string ClienteSinCif = "Cliente Sin CIF S.A.";
    private const string EmpresaProveedora = "Empresa Sur S.L.";
    private const string NombreCentro = "Centro Norte";

    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly TenantActualAmbiental _tenantActual = new() { TenantId = Guid.NewGuid() };

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    /// <summary>
    /// El defecto, por la hoja "Centros": el análisis resuelve el Cliente
    /// empresarial por nombre y mete la fila en el plan como centro a crear
    /// (la pantalla la pinta en verde); al confirmar, la escritura no
    /// encontraba ese nombre y descubría la omisión tarde.
    /// </summary>
    [Fact]
    public async Task Centro_de_un_Cliente_empresarial_sin_CIF_el_analisis_lo_promete_y_la_ejecucion_lo_crea()
    {
        await SembrarAsync(ClienteEmpresarialSinCif(), new Empresa(EmpresaProveedora));

        var libro = NuevoLibroBase();
        EscribirCentro(libro, ClienteSinCif, EmpresaProveedora);

        var plan = await AnalizarAsync(libro);

        plan.Omitidos.Should().BeEmpty();
        var centroDelPlan = plan.Centros.Should().ContainSingle().Subject;
        centroDelPlan.YaExiste.Should().BeFalse("el centro no existe todavía: el análisis promete crearlo");

        var resultado = await EjecutarAsync(plan);

        resultado.CentrosCreados.Should().Be(1, "la escritura tiene que cumplir lo que el análisis prometió");
        resultado.Omitidos.Should().BeEquivalentTo(plan.Omitidos, "confirmar no puede descubrir omisiones que el paso 2 no mostró");

        await using var verificacion = CrearContexto();
        var clienteId = (await verificacion.Empresas.SingleAsync(e => e.RazonSocial == ClienteSinCif)).Id;
        (await verificacion.Centros.CountAsync(c => c.Nombre == NombreCentro && c.ClienteId == clienteId)).Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Solo_se_escriben_las_referencias_al_nombre_nuevo_si_se_aplica_el_cambio(bool reemplazar)
    {
        const string anterior = "Empresa Norte S.L.";
        const string nuevo = "Empresa Norte Renovada S.L.";
        const string cif = "B12345674";
        var existente = Empresa.CrearComoCliente(anterior, cif, false, notas: null, ejecutivoUsuarioId: null);
        await SembrarAsync(existente, new Empresa(EmpresaProveedora));
        using var libro = NuevoLibroBase();
        var clientes = libro.Worksheets.Worksheet("Clientes");
        clientes.Cell(2, 1).Value = nuevo;
        clientes.Cell(2, 2).Value = cif;
        clientes.Cell(2, 3).Value = "N";
        var empresas = libro.Worksheets.Worksheet("Empresas");
        empresas.Cell(2, 1).Value = EmpresaProveedora;
        empresas.Cell(2, 2).Value = nuevo;
        EscribirCentro(libro, nuevo, EmpresaProveedora);

        var plan = await AnalizarAsync(libro);
        plan.Omitidos.Should().BeEmpty();
        plan.Clientes.Should().ContainSingle().Which.YaExiste.Should().BeTrue();
        plan.Empresas.Should().ContainSingle().Which.ClientesAsociados.Should().Equal(nuevo);
        plan.Centros.Should().ContainSingle();

        var resultado = await EjecutarAsync(plan, reemplazar);

        if (reemplazar)
            resultado.Omitidos.Should().BeEmpty();
        else
            resultado.Omitidos.Select(o => (o.Hoja, o.Fila)).Should().Equal(("Empresas", 2), ("Centros", 2));
        await using var verificacion = CrearContexto();
        (await verificacion.Empresas.SingleAsync(e => e.Id == existente.Id)).RazonSocial.Should().Be(reemplazar ? nuevo : anterior);
        (await verificacion.RelacionesEmpresariales.CountAsync()).Should().Be(reemplazar ? 1 : 0);
        (await verificacion.Centros.CountAsync()).Should().Be(reemplazar ? 1 : 0);
    }

    /// <summary>
    /// El mismo defecto por la hoja "Empresas", y aquí el descarte era
    /// totalmente silencioso: la escritura filtraba los clientes asociados que
    /// no estuvieran en su índice sin registrar nada en <c>Omitidos</c>, así
    /// que la Relación Empresarial simplemente no se creaba y ningún contador
    /// ni aviso lo decía.
    /// </summary>
    [Fact]
    public async Task Asociacion_con_un_Cliente_empresarial_sin_CIF_el_analisis_no_advierte_y_la_ejecucion_crea_la_relacion()
    {
        await SembrarAsync(ClienteEmpresarialSinCif());

        var libro = NuevoLibroBase();
        var hojaEmpresas = libro.Worksheets.Worksheet("Empresas");
        hojaEmpresas.Cell(2, 1).Value = EmpresaProveedora;
        hojaEmpresas.Cell(2, 2).Value = ClienteSinCif;

        var plan = await AnalizarAsync(libro);

        plan.Advertencias.Should().BeEmpty("el cliente existe: el análisis no omite la asociación");
        plan.Empresas.Should().ContainSingle().Which.ClientesAsociados.Should().ContainSingle().Which.Should().Be(ClienteSinCif);

        var resultado = await EjecutarAsync(plan);

        resultado.EmpresasCreadas.Should().Be(1);

        await using var verificacion = CrearContexto();
        var clienteId = (await verificacion.Empresas.SingleAsync(e => e.RazonSocial == ClienteSinCif)).Id;
        (await verificacion.RelacionesEmpresariales.CountAsync(r => r.ClienteId == clienteId && r.VigenciaHasta == null))
            .Should().Be(1, "la asociación que el análisis aceptó sin advertencia tiene que existir tras confirmar");
    }

    /// <summary>
    /// La otra mitad de la alineación, en la dirección contraria: una Empresa
    /// que tiene CIF pero NO es Cliente empresarial (aquí una Subcontrata,
    /// <c>EsCritico == null</c>) no puede recibir centros. El análisis ya lo
    /// impedía; la escritura la aceptaba por tener CIF, así que un plan que la
    /// nombre —el handler es un punto de entrada de MediatR por sí mismo, no
    /// solo el segundo paso de esta pantalla— colgaba el centro de una
    /// contraparte que no es cliente de nadie.
    /// </summary>
    [Fact]
    public async Task Empresa_con_CIF_que_no_es_Cliente_empresarial_no_recibe_centros_ni_en_el_analisis_ni_en_la_escritura()
    {
        const string subcontrata = "Subcontrata Con CIF S.L.";

        await SembrarAsync(
            Empresa.CrearComoSubcontrata(subcontrata, "B12345674", nivelServicio: "Estándar"),
            new Empresa(EmpresaProveedora));

        var libro = NuevoLibroBase();
        EscribirCentro(libro, subcontrata, EmpresaProveedora);

        var plan = await AnalizarAsync(libro);

        plan.Centros.Should().BeEmpty("una Subcontrata homónima no es un Cliente");
        plan.Omitidos.Should().ContainSingle(o => o.Hoja == "Centros" && o.Motivo.Contains("No se encontró el Cliente"));

        // El plan que el análisis nunca produciría, ejecutado igualmente: la
        // escritura tiene que aplicar el mismo criterio por su cuenta. Los
        // omitidos se vacían a propósito: así lo que se mide abajo es solo lo
        // que añade la escritura, no lo que el análisis ya había registrado.
        var planForzado = plan with
        {
            Centros = new[]
            {
                new CentroImportadoDto(NombreCentro, subcontrata, EmpresaProveedora, null, null, null, null, YaExiste: false)
            },
            Omitidos = Array.Empty<ItemImportacionDto>()
        };

        var resultado = await EjecutarAsync(planForzado);

        resultado.CentrosCreados.Should().Be(0);
        resultado.Omitidos.Should().ContainSingle(o => o.Motivo.Contains("No se encontró el Cliente"));

        await using var verificacion = CrearContexto();
        (await verificacion.Centros.CountAsync(c => c.Nombre == NombreCentro)).Should().Be(0);
    }

    /// <summary>
    /// La otra puerta por la que "tener CIF" se colaba como si fuera el rol: la
    /// hoja "Clientes" empareja por CIF —clave natural ahí— y puede dar con una
    /// Empresa que todavía no es Cliente empresarial. El análisis ya la cuenta
    /// como fusión (<c>YaExiste</c>, porque el CIF existe) y deja que sus
    /// Centros y asociaciones se resuelvan por nombre; la escritura, en modo
    /// fusionar, la indexaba sin fijar <c>EsCritico</c>, de modo que acababa
    /// con Centros y Relaciones Empresariales colgando de una Empresa que
    /// ninguna consulta reconoce como cliente — y esas relaciones quedaban
    /// además invisibles para <c>asociacionesActuales</c> (filtra por
    /// <c>EsCritico != null</c>), así que ninguna importación posterior podía
    /// volver a cerrarlas.
    ///
    /// Fusionar es "rellenar lo que está vacío sin sobrescribir nada": la fila
    /// declara que esa Empresa es Cliente empresarial y <c>EsCritico</c> está
    /// vacío, así que se rellena. La razón social existente no se toca, y la
    /// condición de Subcontrata (<c>NivelServicio</c>) tampoco se pierde: desde
    /// F3 ambas viven en la misma Empresa y no son excluyentes.
    /// </summary>
    [Fact]
    public async Task Fila_de_Clientes_cuyo_CIF_ya_es_de_una_Subcontrata_la_convierte_en_Cliente_empresarial_al_fusionar()
    {
        const string razonSocial = "Empresa Mixta S.L.";
        const string cif = "B12345674";

        await SembrarAsync(
            Empresa.CrearComoSubcontrata(razonSocial, cif, nivelServicio: "Estándar"),
            new Empresa(EmpresaProveedora));

        var libro = NuevoLibroBase();
        var hojaClientes = libro.Worksheets.Worksheet("Clientes");
        hojaClientes.Cell(2, 1).Value = razonSocial;
        hojaClientes.Cell(2, 2).Value = cif;
        hojaClientes.Cell(2, 3).Value = "N";
        hojaClientes.Cell(2, 4).Value = "43.21";
        hojaClientes.Cell(2, 5).Value = "No tiene SPA";
        EscribirCentro(libro, razonSocial, EmpresaProveedora);

        var plan = await AnalizarAsync(libro);

        plan.Omitidos.Should().BeEmpty();
        plan.Clientes.Should().ContainSingle().Which.YaExiste.Should().BeTrue("el CIF ya existe: el análisis lo cuenta como fusión");
        plan.Centros.Should().ContainSingle();

        var resultado = await EjecutarAsync(plan);

        resultado.ClientesActualizados.Should().Be(1);
        resultado.CentrosCreados.Should().Be(1);

        await using var verificacion = CrearContexto();
        var empresa = await verificacion.Empresas.SingleAsync(e => e.RazonSocial == razonSocial);
        empresa.EsCritico.Should().NotBeNull("la fila de la hoja \"Clientes\" declara que esta Empresa es Cliente");
        empresa.Cnae.Should().Be("43.21");
        empresa.OrganizacionSpa.Should().Be("No tiene SPA");
        empresa.NivelServicio.Should().Be("Estándar", "fusionar rellena lo vacío, no borra lo que ya había");
        (await verificacion.Centros.CountAsync(c => c.ClienteId == empresa.Id)).Should().Be(1);
    }

    /// <summary>
    /// El mismo emparejamiento por CIF contra una Empresa que no es Cliente
    /// empresarial, ahora en modo reemplazar. Esa rama ya lo resolvía —
    /// <c>existente.EsCritico != fila.EsCritico</c> es cierto cuando el
    /// discriminador está vacío— pero nada lo fijaba: el archivo usa aquí la
    /// MISMA razón social a propósito, para que la única condición que puede
    /// disparar la actualización sea la del discriminador.
    /// </summary>
    [Fact]
    public async Task Fila_de_Clientes_cuyo_CIF_ya_es_de_una_Subcontrata_tambien_la_convierte_al_reemplazar()
    {
        const string razonSocial = "Empresa Mixta Reemplazo S.L.";
        const string cif = "B12345674";

        await SembrarAsync(Empresa.CrearComoSubcontrata(razonSocial, cif, nivelServicio: "Estándar"));

        var libro = NuevoLibroBase();
        var hojaClientes = libro.Worksheets.Worksheet("Clientes");
        hojaClientes.Cell(2, 1).Value = razonSocial;
        hojaClientes.Cell(2, 2).Value = cif;
        hojaClientes.Cell(2, 3).Value = "N";
        hojaClientes.Cell(2, 4).Value = "43.21";
        hojaClientes.Cell(2, 5).Value = "No tiene SPA";

        var plan = await AnalizarAsync(libro);
        var resultado = await EjecutarAsync(plan, reemplazar: true);

        resultado.ClientesActualizados.Should().Be(1);

        await using var verificacion = CrearContexto();
        var empresa = await verificacion.Empresas.SingleAsync(e => e.RazonSocial == razonSocial);
        empresa.EsCritico.Should().NotBeNull();
        empresa.Cnae.Should().Be("43.21");
        empresa.OrganizacionSpa.Should().Be("No tiene SPA");
        empresa.NivelServicio.Should().Be("Estándar", "reemplazar sobrescribe los campos de la hoja, no los de otra hoja");
    }

    /// <summary>
    /// Del Excel a la base, con «Reemplazar»: la celda cita mal un Cliente empresarial con el que ya hay una Relación
    /// Empresarial. El nombre se descarta con aviso, el Cliente que sí se encontró se asocia y la Relación sigue vigente.
    /// </summary>
    [Fact]
    public async Task Al_reemplazar_un_Cliente_mal_citado_no_cierra_la_Relacion_Empresarial_vigente()
    {
        var norte = Empresa.CrearComoCliente("Cliente Norte S.A.", "B12345674", esCritico: false, notas: null, ejecutivoUsuarioId: null);
        var sur = Empresa.CrearComoCliente("Cliente Sur S.A.", "A58818501", esCritico: false, notas: null, ejecutivoUsuarioId: null);
        var proveedora = new Empresa(EmpresaProveedora);
        await SembrarAsync(norte, sur, proveedora);
        await using (var seed = CrearContexto())
        {
            seed.RelacionesEmpresariales.Add(RelacionEmpresarial.Crear(proveedora.Id, norte.Id, DateTime.UtcNow.AddDays(-1)));
            await seed.SaveChangesAsync();
        }

        var libro = NuevoLibroBase();
        var hojaEmpresas = libro.Worksheets.Worksheet("Empresas");
        hojaEmpresas.Cell(2, 1).Value = EmpresaProveedora;
        hojaEmpresas.Cell(2, 2).Value = "Cliente Nrote S.A.;Cliente Sur S.A.";

        var plan = await AnalizarAsync(libro);
        var resultado = await EjecutarAsync(plan, reemplazar: true);

        resultado.EmpresasActualizadas.Should().Be(1);
        resultado.Omitidos.Should().BeEmpty();
        resultado.Advertencias.Should().HaveCount(2, "la asociación descartada y que no se ha cerrado ninguna");
        await using var verificacion = CrearContexto();
        (await verificacion.RelacionesEmpresariales.Where(r => r.ProveedoraId == proveedora.Id && r.VigenciaHasta == null)
            .Select(r => r.ClienteId).ToListAsync()).Should().BeEquivalentTo(new[] { norte.Id, sur.Id });
    }

    /// <summary>
    /// Con el candado y la transacción reales, y una Empresa propia nueva (que toma el candado otra vez, anidado): lo escrito
    /// se confirma una sola vez, y lo que se pide después en el mismo contexto no arrastra nada.
    /// </summary>
    [Fact]
    public async Task Al_reemplazar_bajo_el_candado_real_se_escribe_una_vez_y_la_segunda_confirmacion_lo_dice()
    {
        using var libro = NuevoLibroBase();
        libro.Worksheets.Worksheet("Empresas").Cell(2, 1).Value = EmpresaProveedora;
        var plan = await AnalizarAsync(libro);

        var resultados = await Task.WhenAll(
            ConfirmarAsync(plan, reemplazar: true, conCandado: true), ConfirmarAsync(plan, reemplazar: true, conCandado: true));

        resultados.Should().OnlyContain(r => r.EsExitoso);
        resultados.Sum(r => r.Valor.EmpresasCreadas).Should().Be(1);
        await using var verificacion = CrearContexto();
        (await verificacion.Empresas.CountAsync(e => e.RazonSocial == EmpresaProveedora)).Should().Be(1);
    }

    /// <summary>
    /// Dos Clientes cuyo nombre solo cambia en mayúsculas y un Centro que tiene el otro: la hoja Clientes dice por CIF a cuál se
    /// refiere, así que el Centro se crea en ese y la carga no se para.
    /// </summary>
    [Fact]
    public async Task Al_reemplazar_un_Cliente_homonimo_identificado_por_CIF_no_para_la_carga()
    {
        var citado = Empresa.CrearComoCliente("CLIENTE NORTE S.A.", "B12345674", esCritico: false, notas: null, ejecutivoUsuarioId: null);
        var homonimo = Empresa.CrearComoCliente("Cliente Norte S.A.", "A58818501", esCritico: false, notas: null, ejecutivoUsuarioId: null);
        var proveedora = new Empresa(EmpresaProveedora);
        await SembrarAsync(citado, homonimo, proveedora);
        await using (var seed = CrearContexto())
        {
            seed.Centros.Add(new Centro(homonimo.Id, proveedora.Id, NombreCentro));
            await seed.SaveChangesAsync();
        }

        using var libro = NuevoLibroBase();
        var hoja = libro.Worksheets.Worksheet("Clientes");
        (hoja.Cell(2, 1).Value, hoja.Cell(2, 2).Value, hoja.Cell(2, 3).Value) = (citado.RazonSocial, citado.Cif, "N");
        EscribirCentro(libro, citado.RazonSocial, EmpresaProveedora);

        var resultado = await EjecutarAsync(await AnalizarAsync(libro), reemplazar: true);

        resultado.CentrosCreados.Should().Be(1);
        await using var verificacion = CrearContexto();
        (await verificacion.Centros.Select(c => c.ClienteId).ToListAsync()).Should().BeEquivalentTo(new[] { citado.Id, homonimo.Id });
    }

    /// <summary>
    /// Con «Reemplazar», la Relación que el archivo no cita se queda si la Empresa tiene un Centro de ese Cliente, guardado o en el
    /// propio archivo; la de otro Cliente sin operación se cierra en la misma carga.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Al_reemplazar_la_Relacion_con_un_Centro_vivo_se_queda_y_la_otra_se_cierra(bool elCentroVieneEnElArchivo)
    {
        var norte = Empresa.CrearComoCliente("Cliente Norte S.A.", "B12345674", esCritico: false, notas: null, ejecutivoUsuarioId: null);
        var sur = Empresa.CrearComoCliente("Cliente Sur S.A.", "A58818501", esCritico: false, notas: null, ejecutivoUsuarioId: null);
        var proveedora = new Empresa(EmpresaProveedora);
        await SembrarAsync(norte, sur, proveedora);
        await using (var seed = CrearContexto())
        {
            seed.RelacionesEmpresariales.AddRange(
                RelacionEmpresarial.Crear(proveedora.Id, norte.Id, DateTime.UtcNow.AddDays(-1)),
                RelacionEmpresarial.Crear(proveedora.Id, sur.Id, DateTime.UtcNow.AddDays(-1)));
            if (!elCentroVieneEnElArchivo)
                seed.Centros.Add(new Centro(norte.Id, proveedora.Id, NombreCentro, null, null, null, null));
            await seed.SaveChangesAsync();
        }

        using var libro = NuevoLibroBase();
        libro.Worksheets.Worksheet("Empresas").Cell(2, 1).Value = EmpresaProveedora;
        if (elCentroVieneEnElArchivo) EscribirCentro(libro, norte.RazonSocial, EmpresaProveedora);

        var resultado = await ConfirmarAsync(await AnalizarAsync(libro), reemplazar: true, conCandado: true);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Advertencias.Select(a => (a.Hoja, a.Fila, a.Motivo)).Should()
            .Equal(("Empresas", 2, MotivosDeOmision.RelacionConOperacionViva([norte.RazonSocial])));
        await using var verificacion = CrearContexto();
        (await verificacion.RelacionesEmpresariales.Where(r => r.VigenciaHasta == null).Select(r => r.ClienteId).ToListAsync())
            .Should().Equal(norte.Id);
        (await verificacion.Centros.CountAsync()).Should().Be(1);
    }

    /// <summary>
    /// Con «Reemplazar», del Excel a la base: la Relación que había al analizar y el archivo no cita se cierra; si entre medias
    /// se crea otra, no se escribe nada y se pide otro análisis.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Al_reemplazar_solo_se_cierran_las_Relaciones_que_habia_al_analizar(bool nuevaTrasElAnalisis)
    {
        var norte = Empresa.CrearComoCliente("Cliente Norte S.A.", "B12345674", esCritico: false, notas: null, ejecutivoUsuarioId: null);
        var sur = Empresa.CrearComoCliente("Cliente Sur S.A.", "A58818501", esCritico: false, notas: null, ejecutivoUsuarioId: null);
        var proveedora = new Empresa(EmpresaProveedora);
        await SembrarAsync(norte, sur, proveedora);
        async Task RelacionarAsync(Guid clienteId)
        {
            await using var seed = CrearContexto();
            seed.RelacionesEmpresariales.Add(RelacionEmpresarial.Crear(proveedora.Id, clienteId, DateTime.UtcNow.AddDays(-1)));
            await seed.SaveChangesAsync();
        }

        await RelacionarAsync(norte.Id);
        using var libro = NuevoLibroBase();
        libro.Worksheets.Worksheet("Empresas").Cell(2, 1).Value = EmpresaProveedora;
        var plan = await AnalizarAsync(libro);
        if (nuevaTrasElAnalisis) await RelacionarAsync(sur.Id);

        var resultado = await ConfirmarAsync(plan, reemplazar: true);

        if (nuevaTrasElAnalisis)
            resultado.Error.Should().Be(ErroresCargaMasiva.DatosCambiadosDesdeElAnalisis);
        else
            resultado.EsExitoso.Should().BeTrue();
        await using var verificacion = CrearContexto();
        (await verificacion.RelacionesEmpresariales.Where(r => r.VigenciaHasta == null).Select(r => r.ClienteId).ToListAsync())
            .Should().BeEquivalentTo(nuevaTrasElAnalisis ? new[] { norte.Id, sur.Id } : []);
        (await verificacion.OperacionesImportacion.CountAsync()).Should().Be(nuevaTrasElAnalisis ? 0 : 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Solo_se_actualizan_el_centro_y_el_trabajador_de_la_empresa_indicada(bool reemplazar)
    {
        var propia = new Empresa(EmpresaProveedora);
        var contraparte = Empresa.CrearComoSubcontrata("Empresa B", "P1234567D", nivelServicio: "Estándar");
        var clienteEmpresarial = ClienteEmpresarialSinCif();
        await SembrarAsync(propia, contraparte, clienteEmpresarial);
        await using (var seed = CrearContexto())
        {
            seed.Centros.Add(new Centro(clienteEmpresarial.Id, propia.Id, NombreCentro));
            seed.Trabajadores.Add(Trabajador.DeEmpresa(propia.Id, "Ana", "Prueba", "12345678Z"));
            await seed.SaveChangesAsync();
        }

        using var libro = NuevoLibroBase();
        EscribirCentro(libro, ClienteSinCif, contraparte.RazonSocial);
        libro.Worksheets.Worksheet("Centros").Cell(2, 5).Value = "Dirección nueva";
        var hoja = libro.Worksheets.Worksheet("Trabajadores");
        hoja.Cell(2, 1).Value = "Ana";
        hoja.Cell(2, 2).Value = "Prueba";
        hoja.Cell(2, 3).Value = "12345678Z";
        hoja.Cell(2, 4).Value = contraparte.RazonSocial;
        hoja.Cell(2, 6).Value = "nuevo@example.org";

        var plan = await AnalizarAsync(libro);
        var resultado = await EjecutarAsync(plan, reemplazar);

        resultado.Omitidos.Select(o => (o.Hoja, o.Fila)).Should().Equal(("Centros", 2), ("Trabajadores", 2));
        resultado.CentrosActualizados.Should().Be(0);
        resultado.TrabajadoresActualizados.Should().Be(0);
        await using var verificacion = CrearContexto();
        var centro = await verificacion.Centros.SingleAsync();
        centro.EmpresaId.Should().Be(propia.Id);
        centro.Direccion.Should().BeNull();
        var trabajador = await verificacion.Trabajadores.SingleAsync();
        trabajador.EmpresaId.Should().Be(propia.Id);
        trabajador.Email.Should().BeNull();
    }

    [Theory]
    [InlineData("Centros")]
    [InlineData("Trabajadores")]
    [InlineData("Sin cambios")]
    public async Task Reemplazar_exige_las_mismas_fichas_aunque_se_reutilice_la_clave(string cambio)
    {
        var propia = new Empresa(EmpresaProveedora);
        var clienteEmpresarial = ClienteEmpresarialSinCif();
        await SembrarAsync(propia, clienteEmpresarial);
        var centroOriginal = new Centro(clienteEmpresarial.Id, propia.Id, NombreCentro, direccion: "Anterior");
        var trabajadoraOriginal = Trabajador.DeEmpresa(propia.Id, "Ana", "Prueba", "12345678Z", email: "ana@example.org");
        await using (var seed = CrearContexto())
        {
            seed.Centros.Add(centroOriginal);
            seed.Trabajadores.Add(trabajadoraOriginal);
            await seed.SaveChangesAsync();
        }

        using var libro = NuevoLibroBase();
        EscribirCentro(libro, ClienteSinCif, EmpresaProveedora);
        libro.Worksheets.Worksheet("Centros").Cell(2, 5).Value = "Nueva";
        var hoja = libro.Worksheets.Worksheet("Trabajadores");
        hoja.Cell(2, 1).Value = "Ana";
        hoja.Cell(2, 2).Value = "Prueba";
        hoja.Cell(2, 3).Value = "12345678Z";
        hoja.Cell(2, 4).Value = EmpresaProveedora;
        hoja.Cell(2, 6).Value = "nuevo@example.org";
        var plan = await AnalizarAsync(libro);
        plan.Centros.Single().YaExiste.Should().BeTrue();
        plan.Trabajadores.Single().YaExiste.Should().BeTrue();

        await using (var otra = CrearContexto())
        {
            if (cambio == "Centros")
            {
                (await otra.Centros.SingleAsync()).Actualizar("Centro renombrado", null, "Anterior", null, null);
                await otra.SaveChangesAsync();
                otra.Centros.Add(new Centro(clienteEmpresarial.Id, propia.Id, NombreCentro, direccion: "Distinta"));
                await otra.SaveChangesAsync();
            }
            if (cambio == "Trabajadores")
            {
                (await otra.Trabajadores.SingleAsync()).CorregirDocumentoIdentidad("00000000T");
                await otra.SaveChangesAsync();
                otra.Trabajadores.Add(Trabajador.DeEmpresa(propia.Id, "Eva", "Prueba", "12345678Z", email: "eva@example.org"));
                await otra.SaveChangesAsync();
            }
        }

        var resultado = await ConfirmarAsync(plan, reemplazar: true, conCandado: true);
        var estable = cambio == "Sin cambios";
        resultado.EsExitoso.Should().Be(estable);
        if (estable)
            (resultado.Valor.CentrosActualizados, resultado.Valor.TrabajadoresActualizados).Should().Be((1, 1));
        else
            resultado.Error.Should().Be(ErroresCargaMasiva.DatosCambiadosDesdeElAnalisis);

        await using var verificacion = CrearContexto();
        (await verificacion.OperacionesImportacion.CountAsync()).Should().Be(estable ? 1 : 0);
        var centro = await verificacion.Centros.SingleAsync(c => c.Id == centroOriginal.Id);
        var trabajadora = await verificacion.Trabajadores.SingleAsync(t => t.Id == trabajadoraOriginal.Id);
        centro.Direccion.Should().Be(estable ? "Nueva" : "Anterior");
        trabajadora.Email.Should().Be(estable ? "nuevo@example.org" : "ana@example.org");
        if (cambio == "Centros")
        {
            centro.Nombre.Should().Be("Centro renombrado");
            (await verificacion.Centros.SingleAsync(c => c.Nombre == NombreCentro)).Direccion.Should().Be("Distinta");
        }
        if (cambio == "Trabajadores")
        {
            trabajadora.Dni.Should().Be("00000000T");
            (await verificacion.Trabajadores.SingleAsync(t => t.Dni == "12345678Z")).Email.Should().Be("eva@example.org");
        }
    }

    /// <summary>La misma regla en las hojas «Clientes» (clave, el CIF) y «Empresas» (clave, la razón social).</summary>
    [Theory]
    [InlineData("Clientes")]
    [InlineData("Empresas")]
    [InlineData("Sin cambios")]
    public async Task Reemplazar_exige_los_mismos_Clientes_y_Empresas_aunque_se_reutilice_la_clave(string cambio)
    {
        var proveedora = new Empresa(EmpresaProveedora);
        var cliente = Empresa.CrearComoCliente("Cliente Norte S.A.", "B12345674", esCritico: false, notas: null, ejecutivoUsuarioId: null);
        var sur = Empresa.CrearComoCliente("Cliente Sur S.A.", "P1234567D", esCritico: false, notas: null, ejecutivoUsuarioId: null);
        await SembrarAsync(proveedora, cliente, sur);
        async Task RelacionarAsync(Guid proveedoraId)
        {
            await using var seed = CrearContexto();
            seed.RelacionesEmpresariales.Add(RelacionEmpresarial.Crear(proveedoraId, sur.Id, DateTime.UtcNow.AddDays(-1)));
            await seed.SaveChangesAsync();
        }

        await RelacionarAsync(proveedora.Id);
        using var libro = NuevoLibroBase();
        var hoja = libro.Worksheets.Worksheet("Clientes");
        (hoja.Cell(2, 1).Value, hoja.Cell(2, 2).Value, hoja.Cell(2, 3).Value) = ("Cliente Norte Renovado S.A.", "B12345674", "C");
        libro.Worksheets.Worksheet("Empresas").Cell(2, 1).Value = EmpresaProveedora;
        var plan = await AnalizarAsync(libro);
        plan.Clientes.Single().YaExiste.Should().BeTrue();
        plan.Empresas.Single().YaExiste.Should().BeTrue();

        Empresa? otra = null;
        await using (var sesion = CrearContexto())
        {
            if (cambio == "Clientes")
            {
                (await sesion.Empresas.SingleAsync(e => e.Id == cliente.Id)).ActualizarComoCliente(cliente.RazonSocial, "A58818501", false, null);
                await sesion.SaveChangesAsync();
                otra = Empresa.CrearComoCliente("Cliente Distinto S.A.", "B12345674", esCritico: false, notas: null, ejecutivoUsuarioId: null);
            }
            if (cambio == "Empresas")
            {
                (await sesion.Empresas.SingleAsync(e => e.Id == proveedora.Id)).Actualizar("Proveedora renombrada S.L.", null, null);
                await sesion.SaveChangesAsync();
                otra = new Empresa(EmpresaProveedora);
            }
            if (otra is not null)
            {
                sesion.Empresas.Add(otra);
                await sesion.SaveChangesAsync();
            }
        }
        if (cambio == "Empresas") await RelacionarAsync(otra!.Id);

        var resultado = await ConfirmarAsync(plan, reemplazar: true, conCandado: true);

        await using var verificacion = CrearContexto();
        using var todas = new FluentAssertions.Execution.AssertionScope();
        var estable = cambio == "Sin cambios";
        var clienteFinal = await verificacion.Empresas.SingleAsync(e => e.Id == (cambio == "Clientes" ? otra!.Id : cliente.Id));
        (clienteFinal.RazonSocial, clienteFinal.EsCritico).Should().Be(cambio switch
        {
            "Clientes" => ("Cliente Distinto S.A.", (bool?)false),
            "Empresas" => ("Cliente Norte S.A.", false),
            _ => ("Cliente Norte Renovado S.A.", true),
        });
        (await verificacion.RelacionesEmpresariales.Where(r => r.VigenciaHasta == null).Select(r => r.ProveedoraId).ToListAsync())
            .Should().BeEquivalentTo(cambio switch
            {
                "Empresas" => new[] { proveedora.Id, otra!.Id },
                "Clientes" => [proveedora.Id],
                _ => Array.Empty<Guid>(),
            });
        (await verificacion.OperacionesImportacion.CountAsync()).Should().Be(estable ? 1 : 0);
        resultado.EsExitoso.Should().Be(estable);
        if (!estable) resultado.Error.Should().Be(ErroresCargaMasiva.DatosCambiadosDesdeElAnalisis);
    }

    /// <summary>
    /// Un campo que la base no admite omite su fila y el resto del archivo se guarda: la dirección de un Centro (el dominio
    /// no la limita) y el correo al actualizar un Trabajador, cuya ficha queda como estaba.
    /// </summary>
    [Fact]
    public async Task Un_campo_demasiado_largo_omite_su_fila_y_el_resto_del_archivo_se_guarda()
    {
        var cliente = Empresa.CrearComoCliente("Cliente Norte S.A.", "B12345674", esCritico: false, notas: null, ejecutivoUsuarioId: null);
        var proveedora = new Empresa(EmpresaProveedora);
        await SembrarAsync(cliente, proveedora);
        var nacimiento = new DateOnly(1980, 1, 1);
        await using (var seed = CrearContexto())
        {
            seed.Trabajadores.Add(Trabajador.DeEmpresa(proveedora.Id, "Marta", "Ruiz", "12345678Z", nacimiento, "actual@ejemplo.es"));
            await seed.SaveChangesAsync();
        }

        var libro = NuevoLibroBase();
        EscribirCentro(libro, "Cliente Norte S.A.", EmpresaProveedora);
        var hojaCentros = libro.Worksheets.Worksheet("Centros");
        hojaCentros.Cell(2, 5).Value = new string('A', Centro.LongitudMaximaDireccion + 1);
        hojaCentros.Cell(3, 1).Value = "Centro Sur";
        hojaCentros.Cell(3, 2).Value = "Cliente Norte S.A.";
        hojaCentros.Cell(3, 3).Value = EmpresaProveedora;

        var hoja = libro.Worksheets.Worksheet("Trabajadores");
        hoja.Cell(2, 1).Value = "Marta";
        hoja.Cell(2, 2).Value = "Ruiz";
        hoja.Cell(2, 3).Value = "12345678Z";
        hoja.Cell(2, 4).Value = EmpresaProveedora;
        var plan = await AnalizarAsync(libro);
        // El correo se pone en el plan a mano: el análisis ya omite esa fila, y aquí se mira la escritura.
        plan = plan with
        {
            Trabajadores =
            [
                new TrabajadorImportadoDto(EmpresaProveedora, "Marta", "Ruiz", "12345678Z", new DateOnly(1990, 5, 5),
                    new string('a', Trabajador.LongitudMaximaEmail + 1), YaExiste: true, Hoja: "Trabajadores", Fila: 2),
            ],
        };
        var resultado = await EjecutarAsync(plan, reemplazar: true);

        resultado.CentrosCreados.Should().Be(1);
        resultado.TrabajadoresActualizados.Should().Be(0);
        resultado.Omitidos.Select(o => (o.Hoja, o.Fila)).Should().Equal(("Centros", 2), ("Trabajadores", 2));
        await using var verificacion = CrearContexto();
        (await verificacion.Centros.Select(c => c.Nombre).ToListAsync()).Should().Equal("Centro Sur");
        var trabajador = await verificacion.Trabajadores.SingleAsync();
        (trabajador.FechaNacimiento, trabajador.Email).Should().Be((nacimiento, "actual@ejemplo.es"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_DNI_nuevo_conserva_la_Empresa_empleadora_citada_solo_en_Trabajadores(bool reemplazar)
    {
        var norte = new Empresa("Norte");
        var sur = new Empresa("Sur");
        await SembrarAsync(norte, sur);
        using var libro = NuevoLibroBase();
        var hoja = libro.Worksheets.Worksheet("Trabajadores");
        (hoja.Cell(2, 1).Value, hoja.Cell(2, 2).Value, hoja.Cell(2, 3).Value, hoja.Cell(2, 4).Value) =
            ("Ana", "Prueba", "12345678Z", "Norte");
        var plan = await AnalizarAsync(libro);
        plan.Empresas.Should().BeEmpty();
        plan.Clientes.Should().BeEmpty();
        plan.Trabajadores.Should().ContainSingle().Which.YaExiste.Should().BeFalse();

        await using (var otra = CrearContexto())
        {
            (await otra.Empresas.SingleAsync(e => e.Id == norte.Id)).Actualizar("Este", null, null);
            await otra.SaveChangesAsync();
            (await otra.Empresas.SingleAsync(e => e.Id == sur.Id)).Actualizar("Norte", null, null);
            await otra.SaveChangesAsync();
        }

        var resultado = await ConfirmarAsync(plan, reemplazar, conCandado: true);

        resultado.EsExitoso.Should().BeFalse();
        resultado.Error.Should().Be(ErroresCargaMasiva.DatosCambiadosDesdeElAnalisis);
        await using var verificacion = CrearContexto();
        (await verificacion.Trabajadores.AnyAsync()).Should().BeFalse();
        (await verificacion.OperacionesImportacion.AnyAsync()).Should().BeFalse();
    }

    /// <summary>
    /// Cliente empresarial creado como tal y luego editado sin CIF
    /// (<see cref="Empresa.Actualizar"/> admite <c>cif</c> nulo y no toca
    /// <c>EsCritico</c>): queda con <c>EsCritico != null</c> y <c>Cif == null</c>.
    /// </summary>
    private static Empresa ClienteEmpresarialSinCif()
    {
        var cliente = Empresa.CrearComoCliente(ClienteSinCif, "B12345674", esCritico: false, notas: null, ejecutivoUsuarioId: null);
        cliente.Actualizar(ClienteSinCif, cif: null);
        return cliente;
    }

    private async Task SembrarAsync(params Empresa[] empresas)
    {
        await using var seed = CrearContexto();
        seed.Empresas.AddRange(empresas);
        await seed.SaveChangesAsync();
    }

    private static void EscribirCentro(XLWorkbook libro, string razonSocialCliente, string razonSocialEmpresa)
    {
        var hoja = libro.Worksheets.Worksheet("Centros");
        hoja.Cell(2, 1).Value = NombreCentro;
        hoja.Cell(2, 2).Value = razonSocialCliente;
        hoja.Cell(2, 3).Value = razonSocialEmpresa;
    }

    private static XLWorkbook NuevoLibroBase() => LibroCombinadoEnBlanco.Crear();

    /// <summary>
    /// Límite de Empresa propia (D-P11): con la misma regla real en las dos mitades, la vista previa promete exactamente lo
    /// que la confirmación crea, y omite con el mismo motivo la segunda Empresa y lo que colgaba de ella.
    /// </summary>
    [Fact]
    public async Task Dos_Empresas_nuevas_el_analisis_y_la_ejecucion_cuentan_lo_mismo()
    {
        await SembrarAsync(ClienteEmpresarialSinCif());

        var libro = NuevoLibroBase();
        var empresas = libro.Worksheets.Worksheet("Empresas");
        empresas.Cell(2, 1).Value = EmpresaProveedora;
        empresas.Cell(3, 1).Value = "Empresa Norte S.L.";
        var trabajadores = libro.Worksheets.Worksheet("Trabajadores");
        trabajadores.Cell(2, 1).Value = "Marta";
        trabajadores.Cell(2, 2).Value = "Ruiz";
        trabajadores.Cell(2, 3).Value = "12345678Z";
        trabajadores.Cell(2, 4).Value = "Empresa Norte S.L.";

        PlanImportacionCombinadaDto plan;
        await using (var contexto = CrearContexto())
        {
            var servicio = new ClosedXmlPlantillaCombinadaService(contexto, contexto, contexto,
                new LimiteEmpresaPropia(contexto, _tenantActual, new AlertaOperativaInerte(),
                    new CandadoEmpresaPropia(contexto, new TransaccionDeComando(contexto), _tenantActual)));
            using var flujo = new MemoryStream();
            libro.SaveAs(flujo);
            flujo.Position = 0;
            plan = await servicio.AnalizarAsync(flujo, null);
        }

        plan.Empresas.Should().ContainSingle().Which.RazonSocial.Should().Be(EmpresaProveedora);
        plan.Trabajadores.Should().BeEmpty();
        plan.Omitidos.Select(o => (o.Hoja, o.Fila)).Should().Equal(("Empresas", 3), ("Trabajadores", 2));

        var resultado = (await ConfirmarAsync(plan, reemplazar: false, conCandado: true)).Valor;

        resultado.EmpresasCreadas.Should().Be(plan.Empresas.Count);
        resultado.TrabajadoresCreados.Should().Be(plan.Trabajadores.Count);
        // La fila que el análisis ya quitó sigue avisando a Soporte TALVEG al confirmar.
        plan.LimiteEmpresaRechazado.Should().BeTrue();
    }

    private async Task<PlanImportacionCombinadaDto> AnalizarAsync(XLWorkbook libro)
    {
        await using var contexto = CrearContexto();
        var servicio = new ClosedXmlPlantillaCombinadaService(contexto, contexto, contexto, new LimiteEmpresaPropiaSinAplicar());

        using var flujo = new MemoryStream();
        libro.SaveAs(flujo);
        flujo.Position = 0;
        return await servicio.AnalizarAsync(flujo, null);
    }

    private async Task<ResultadoImportacionCombinadaDto> EjecutarAsync(PlanImportacionCombinadaDto plan, bool reemplazar = false) =>
        (await ConfirmarAsync(plan, reemplazar)).Valor;

    private async Task<Result<ResultadoImportacionCombinadaDto>> ConfirmarAsync(
        PlanImportacionCombinadaDto plan, bool reemplazar, bool conCandado = false)
    {
        await using var contexto = CrearContexto();
        var handler = new EjecutarImportacionCombinadaCommandHandler(
            new EmpresaRepository(contexto),
            new RelacionEmpresarialRepository(contexto),
            new CentroRepository(contexto),
            new TrabajadorRepository(contexto),
            contexto, contexto, contexto, new OperacionImportacionRepository(contexto),
            new AutorizacionEscrituraEfectivaFalsa(), new AlcanceDatosServiceFalso(),
            conCandado
                ? new LimiteEmpresaPropia(contexto, _tenantActual, new AlertaOperativaInerte(),
                    new CandadoEmpresaPropia(contexto, new TransaccionDeComando(contexto), _tenantActual))
                : new LimiteEmpresaPropiaSinAplicar(),
            new CaeManager.Application.Centros.RequisitosMinimosDeCentro(contexto, new TipoDocumentoCentroRepository(contexto)),
            new CaeManager.Application.RelacionesEmpresariales.GuardDeCierreDeArista(contexto, contexto, contexto));

        return await handler.Handle(
            new EjecutarImportacionCombinadaCommand(plan, ReemplazarExistentes: reemplazar), CancellationToken.None);
    }

    private CaeManagerDbContext CrearContexto()
    {
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql =>
            {
                npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL");
                // Fiel a ConfiguracionDeContexto.Aplicar (producción real) — ver
                // hydra-postgres-retry-strategy-vs-transaccion-explicita.
                npgsql.EnableRetryOnFailure(maxRetryCount: 6, maxRetryDelay: TimeSpan.FromSeconds(30), errorCodesToAdd: null);
            })
            .AddInterceptors(new TenantSelladoInterceptor(_tenantActual))
            .Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), _tenantActual);
    }
}
