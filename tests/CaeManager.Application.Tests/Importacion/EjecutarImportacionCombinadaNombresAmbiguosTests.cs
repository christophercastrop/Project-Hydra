using CaeManager.Application.Common;
using CaeManager.Application.Importacion;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.RelacionesEmpresariales;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Importacion;

/// <summary>
/// La Combinada ante Clientes empresariales cuya razón social solo difiere en mayúsculas (C-06): nunca se resuelve al
/// azar (ni gana la última fila), el nombre ambiguo omite las filas que lo citan, y una Relación Empresarial vigente
/// no se cierra por un nombre que la importación no ha podido resolver.
/// </summary>
public class EjecutarImportacionCombinadaNombresAmbiguosTests
{
    private const string CifUno = "B12345674";
    private const string CifDos = "P1234567D";
    private const string EmpresaProveedora = "Instalaciones Únicas S.L.";
    private const string ClienteUnico = "Cliente Único S.A.";

    private static Empresa Cliente(string razonSocial, string cif) =>
        Empresa.CrearComoCliente(razonSocial, cif, false, notas: null, ejecutivoUsuarioId: null);

    private static EscenarioImportacionCombinada ConDosClientesHomonimos(out Empresa acme, out Empresa acmeMayusculas)
    {
        var escenario = new EscenarioImportacionCombinada();
        acme = Cliente("Acme S.L.", CifUno);
        acmeMayusculas = Cliente("ACME S.L.", CifDos);
        escenario.EmpresaRepositorio.Empresas.Add(acme);
        escenario.EmpresaRepositorio.Empresas.Add(acmeMayusculas);
        escenario.EmpresaRepositorio.Empresas.Add(new Empresa(EmpresaProveedora));
        return escenario;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_CIF_ya_conocido_no_permite_incorporar_un_Cliente_empresarial_sin_prevencion(bool reemplazar)
    {
        var escenario = new EscenarioImportacionCombinada();
        var existente = Empresa.CrearComoContraparte("Empresa Norte", CifUno);
        escenario.EmpresaRepositorio.Empresas.Add(existente);
        var plan = EscenarioImportacionCombinada.Plan(clientes:
            [new ClienteImportadoDto("Otro nombre", CifUno, false, YaExiste: true, Fila: 4, Cnae: "43.21")]);

        var resultado = await escenario.EjecutarAsync(plan, reemplazar);

        resultado.ClientesActualizados.Should().Be(0);
        resultado.Omitidos.Should().Contain(o => o.Fila == 4 && o.Motivo.Contains("Organización SPA"));
        existente.EsCritico.Should().BeNull();
        existente.RazonSocial.Should().Be("Empresa Norte");
        existente.Cnae.Should().BeNull();
    }

    [Fact]
    public async Task Con_Reemplazar_un_Cliente_ambiguo_no_cierra_las_Relaciones_Empresariales_vigentes_ni_cuenta_la_fila()
    {
        var escenario = ConDosClientesHomonimos(out var acme, out _);
        var proveedora = escenario.EmpresaRepositorio.Empresas.Single(e => e.RazonSocial == EmpresaProveedora);
        escenario.EmpresaRepositorio.Empresas.Add(Cliente(ClienteUnico, "A58818501"));
        // La Relación vigente es con el Cliente que el nombre ambiguo no deja resolver: al quedar fuera de los
        // "deseados", Reemplazar la cerraría por ausencia.
        escenario.RelacionesExistentes.Add(RelacionEmpresarial.Crear(proveedora.Id, acme.Id, DateTime.UtcNow));
        escenario.Relaciones.Permitir = true;
        var plan = EscenarioImportacionCombinada.Plan(empresas:
            [new EmpresaCombinadaImportadaDto(EmpresaProveedora, ["Acme S.L.", ClienteUnico], YaExiste: true, Fila: 2)]);

        var resultado = await escenario.EjecutarAsync(plan, reemplazar: true);

        escenario.Relaciones.Cerradas.Should().BeEmpty(
            "la fila no pudo resolver uno de sus Clientes: cerrar las demás Relaciones por 'ausencia' destruiría datos vigentes");
        escenario.Relaciones.Agregadas.Should().BeEmpty();
        resultado.Omitidos.Should().ContainSingle().Which.Motivo.Should().Contain("Hay varios Clientes empresariales");
        resultado.EmpresasActualizadas.Should().Be(0, "una fila omitida no se cuenta además como actualizada");
    }

    private const string ClienteDescartado = "Cliente Unico S.A";

    /// <summary>
    /// El archivo llama «Empresa B» a un CIF que no es el de «Empresa B». La fila de Clientes se omite y las que citan ese
    /// nombre también, sea el CIF de otro Cliente, de nadie o de una fila que el análisis ya había omitido.
    /// </summary>
    [Theory]
    [InlineData(CifUno, false, true)]
    [InlineData(CifUno, true, true)]
    [InlineData("A58818501", false, true)]
    [InlineData("A58818501", false, false)]
    [InlineData("A58818501", true, true)]
    public async Task Un_nombre_con_el_CIF_de_otro_no_cierra_Relaciones_ni_crea_Centros(string cif, bool omitidaAlAnalizar, bool reemplazar)
    {
        var escenario = new EscenarioImportacionCombinada();
        var porCif = Cliente("Empresa A", CifUno);
        var porNombre = Cliente("Empresa B", CifDos);
        var propia = new Empresa(EmpresaProveedora);
        escenario.EmpresaRepositorio.Empresas.AddRange([propia, porCif, porNombre]);
        escenario.RelacionesExistentes.Add(RelacionEmpresarial.Crear(propia.Id, porCif.Id, DateTime.UtcNow));
        escenario.Relaciones.Permitir = true;
        var plan = EscenarioImportacionCombinada.Plan(
            clientes: omitidaAlAnalizar ? [] : [new ClienteImportadoDto(porNombre.RazonSocial, cif, false, YaExiste: cif == CifUno, Fila: 2, Cnae: "43.21", OrganizacionSpa: "No tiene SPA")],
            empresas: [new EmpresaCombinadaImportadaDto(EmpresaProveedora, [porNombre.RazonSocial], YaExiste: true, Fila: 3)],
            centros: [new CentroImportadoDto("Centro A", porNombre.RazonSocial, EmpresaProveedora, null, null, null, null, YaExiste: false, Fila: 4)],
            clientesOmitidos: omitidaAlAnalizar ? [new ClienteOmitidoDto(porNombre.RazonSocial, cif)] : null);

        var resultado = await escenario.EjecutarAsync(plan, reemplazar);

        escenario.Relaciones.Cerradas.Should().BeEmpty();
        escenario.Relaciones.Agregadas.Should().BeEmpty();
        escenario.CentroRepositorio.Centros.Should().BeEmpty();
        resultado.Omitidos.Where(o => o.Hoja != "Clientes").Select(o => (o.Hoja, o.Fila)).Should().Equal(("Empresas", 3), ("Centros", 4));
        resultado.Omitidos.Where(o => o.Hoja != "Clientes").Should().OnlyContain(o => o.Motivo == MotivosDeOmision.ClienteConOtroCif(porNombre.RazonSocial));
        resultado.Omitidos.Count(o => o.Hoja == "Clientes").Should().Be(omitidaAlAnalizar ? 0 : 1);
    }

    /// <summary>
    /// Lo mismo con el nombre citado como Empresa, sea un Cliente o una Subcontrata, con autoridad total o acotada y aunque
    /// solo cambien las mayúsculas: no se escribe en la Empresa que lleva ese nombre con otro CIF.
    /// </summary>
    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(false, false, false, true)]
    [InlineData(false, false, true, false)]
    [InlineData(false, false, true, true)]
    [InlineData(false, true, false, false)]
    [InlineData(false, true, false, true)]
    [InlineData(false, true, true, false)]
    [InlineData(false, true, true, true)]
    [InlineData(true, false, false, false)]
    [InlineData(true, false, false, true)]
    [InlineData(true, false, true, false)]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, false, false)]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, false)]
    [InlineData(true, true, true, true)]
    public async Task Un_nombre_citado_como_Empresa_con_el_CIF_de_otra_no_escribe_en_ella(
        bool subcontrata, bool acotada, bool enMayusculas, bool omitidaAlAnalizar)
    {
        var escenario = new EscenarioImportacionCombinada();
        var otra = Cliente("Empresa A", CifUno);
        var citada = subcontrata ? Empresa.CrearComoSubcontrata("Empresa B", CifDos, nivelServicio: "Estándar") : Cliente("Empresa B", CifDos);
        var cliente = Cliente(ClienteUnico, "A58818501");
        escenario.EmpresaRepositorio.Empresas.AddRange([otra, citada, cliente]);
        escenario.Relaciones.Permitir = true;
        var nombre = enMayusculas ? "EMPRESA B" : "Empresa B";
        var plan = EscenarioImportacionCombinada.Plan(
            clientes: omitidaAlAnalizar ? [] : [new ClienteImportadoDto(nombre, CifUno, false, YaExiste: true, Fila: 2)],
            empresas: [new EmpresaCombinadaImportadaDto(nombre, [ClienteUnico], YaExiste: true, Fila: 3)],
            centros: [new CentroImportadoDto("Centro A", ClienteUnico, nombre, null, null, null, null, YaExiste: false, Fila: 4)],
            trabajadores: [new TrabajadorImportadoDto(nombre, "Ana", "Prueba", "12345678Z", null, null, YaExiste: false, Fila: 5)],
            clientesOmitidos: omitidaAlAnalizar ? [new ClienteOmitidoDto(nombre, CifUno)] : null);
        var alcance = acotada
            ? new CaeManager.Application.Tests.Clientes.AlcanceDatosServiceFalso(
                tieneAccesoTotal: false, clienteIdsVisibles: [otra.Id, citada.Id, cliente.Id], empresaIdsParaGestion: [otra.Id, citada.Id, cliente.Id],
                centroIdsParaGestion: [], trabajadorIdsVisibles: [])
            : null;

        // Con Reemplazar y solo otras mayúsculas, la fila renombraría a «Empresa A» y el nombre ya sería ambiguo por sí mismo.
        var resultado = await escenario.EjecutarAsync(
            plan, reemplazar: !enMayusculas, alcance, acotada ? AutoridadCargaMasiva.Acotada : AutoridadCargaMasiva.Total);

        escenario.Relaciones.Agregadas.Should().BeEmpty();
        escenario.CentroRepositorio.Centros.Should().BeEmpty();
        (resultado.EmpresasActualizadas, resultado.EmpresasCreadas, resultado.TrabajadoresCreados).Should().Be((0, 0, 0));
        var queCitan = resultado.Omitidos.Where(o => o.Hoja != "Clientes").ToList();
        queCitan.Select(o => (o.Hoja, o.Fila)).Should().Equal(("Empresas", 3), ("Centros", 4), ("Trabajadores", 5));
        queCitan.Should().OnlyContain(o => o.Motivo == MotivosDeOmision.EmpresaConOtroCif(nombre));
    }

    private const string CifLibre = "A58818501";

    /// <summary>
    /// La hoja Clientes declara un nombre que nadie lleva y su fila no entra con él. La hoja Empresas no lo da de alta por su
    /// cuenta: quedaría como Empresa propia y sin CIF.
    /// </summary>
    [Theory]
    [InlineData(CifUno, true, false, false)]
    [InlineData(CifUno, true, true, false)]
    [InlineData(CifUno, true, false, true)]
    [InlineData(CifUno, true, true, true)]
    [InlineData(CifDos, true, false, false)]
    [InlineData(CifDos, true, true, false)]
    [InlineData(CifDos, true, false, true)]
    [InlineData(CifDos, true, true, true)]
    [InlineData(CifLibre, true, false, false)]
    [InlineData(CifLibre, true, true, false)]
    [InlineData(CifLibre, true, false, true)]
    [InlineData(CifLibre, true, true, true)]
    [InlineData(CifUno, false, false, false)]
    [InlineData(CifUno, false, false, true)]
    [InlineData(CifDos, false, false, true)]
    [InlineData(CifDos, false, true, true)]
    public async Task Un_nombre_declarado_en_Clientes_que_no_entra_no_se_da_de_alta_como_Empresa(
        string cif, bool omitidaAlAnalizar, bool reemplazar, bool acotada)
    {
        const string nombre = "Empresa Nueva S.L.";
        var escenario = new EscenarioImportacionCombinada();
        var activa = Cliente("Empresa A", CifUno);
        var deBaja = Cliente("Empresa de baja", CifDos);
        deBaja.MarcarComoEliminado(Guid.NewGuid());
        escenario.EmpresaRepositorio.Empresas.AddRange([activa, deBaja]);
        var plan = EscenarioImportacionCombinada.Plan(
            clientes: omitidaAlAnalizar ? [] : [new ClienteImportadoDto(nombre, cif, false, YaExiste: false, Fila: 2, Cnae: "43.21", OrganizacionSpa: "No tiene SPA")],
            empresas: [new EmpresaCombinadaImportadaDto(nombre.ToUpperInvariant(), [], YaExiste: false, Fila: 3)],
            trabajadores: [new TrabajadorImportadoDto(nombre, "Ana", "Prueba", "12345678Z", null, null, YaExiste: false, Fila: 4)],
            clientesOmitidos: omitidaAlAnalizar ? [new ClienteOmitidoDto(nombre, cif)] : null);

        var resultado = await escenario.EjecutarAsync(plan, reemplazar, acotada ? CarteraDe(activa) : null,
            acotada ? AutoridadCargaMasiva.Acotada : AutoridadCargaMasiva.Total);

        escenario.EmpresaRepositorio.Empresas.Should().Equal(activa, deBaja);
        (resultado.EmpresasCreadas, resultado.TrabajadoresCreados).Should().Be((0, 0));
        var queCitan = resultado.Omitidos.Where(o => o.Hoja != "Clientes").ToList();
        queCitan.Select(o => (o.Hoja, o.Fila)).Should().Equal(("Empresas", 3), ("Trabajadores", 4));
        (queCitan[0].Motivo == MotivosDeOmision.EmpresaDeFilaClienteSinImportar(nombre.ToUpperInvariant())).Should().Be(!acotada,
            "con cartera acotada el motivo no distingue si existe");
    }

    [Fact]
    public async Task Un_Cliente_nuevo_citado_tambien_como_Empresa_entra_con_su_CIF_y_su_Trabajador()
    {
        const string nombre = "Empresa Nueva S.L.";
        var escenario = new EscenarioImportacionCombinada();
        var plan = EscenarioImportacionCombinada.Plan(
            clientes: [new ClienteImportadoDto(nombre, CifLibre, false, YaExiste: false, Fila: 2, Cnae: "43.21", OrganizacionSpa: "No tiene SPA")],
            empresas: [new EmpresaCombinadaImportadaDto(nombre, [], YaExiste: false, Fila: 3)],
            trabajadores: [new TrabajadorImportadoDto(nombre, "Ana", "Prueba", "12345678Z", null, null, YaExiste: false, Fila: 4)]);

        var resultado = await escenario.EjecutarAsync(plan);

        resultado.Omitidos.Should().BeEmpty();
        escenario.EmpresaRepositorio.Empresas.Should().ContainSingle().Which.Cif.Should().Be(CifLibre);
        resultado.TrabajadoresCreados.Should().Be(1);
    }

    private static CaeManager.Application.Tests.Clientes.AlcanceDatosServiceFalso CarteraDe(params Empresa[] empresas) =>
        new(tieneAccesoTotal: false, clienteIdsVisibles: [.. empresas.Select(e => e.Id)], empresaIdsParaGestion: [.. empresas.Select(e => e.Id)],
            centroIdsParaGestion: [], trabajadorIdsVisibles: []);

    [Theory]
    [InlineData(CifUno, false, false)]
    [InlineData(CifUno, false, true)]
    [InlineData(CifUno, true, false)]
    [InlineData(CifUno, true, true)]
    [InlineData("B10380202", false, true)]
    public async Task Con_cartera_acotada_un_CIF_ajeno_o_libre_no_desvia_las_referencias_a_una_Empresa_visible_sin_CIF(
        string cif, bool deBaja, bool reemplazar)
    {
        var escenario = new EscenarioImportacionCombinada();
        var ajena = Cliente("Empresa ajena", CifUno);
        if (deBaja) ajena.MarcarComoEliminado(Guid.NewGuid());
        var visible = Cliente("Empresa B", CifDos);
        visible.Actualizar(visible.RazonSocial, null);
        var propia = new Empresa(EmpresaProveedora);
        var vigente = Cliente(ClienteUnico, CifLibre);
        escenario.EmpresaRepositorio.Empresas.AddRange([ajena, visible, propia, vigente]);
        escenario.RelacionesExistentes.Add(RelacionEmpresarial.Crear(propia.Id, vigente.Id, DateTime.UtcNow));
        escenario.Relaciones.Permitir = true;
        const string nombre = "EMPRESA B";
        var plan = EscenarioImportacionCombinada.Plan(
            clientes: [new ClienteImportadoDto(visible.RazonSocial, cif, false, YaExiste: false, Fila: 2, Cnae: "43.21", OrganizacionSpa: "No tiene SPA")],
            empresas:
            [
                new EmpresaCombinadaImportadaDto(EmpresaProveedora, [visible.RazonSocial], YaExiste: true, Fila: 3, ClientesConRelacion: [vigente.Id]),
                new EmpresaCombinadaImportadaDto(nombre, [ClienteUnico], YaExiste: true, Fila: 4),
            ],
            centros:
            [
                new CentroImportadoDto("Centro A", nombre, EmpresaProveedora, null, null, null, null, YaExiste: false, Fila: 5),
                new CentroImportadoDto("Centro B", ClienteUnico, visible.RazonSocial, null, null, null, null, YaExiste: false, Fila: 6),
            ],
            trabajadores: [new TrabajadorImportadoDto(nombre, "Ana", "Prueba", "12345678Z", null, null, YaExiste: false, Fila: 7)]);

        var resultado = await escenario.EjecutarAsync(plan, reemplazar, CarteraDe(visible, propia, vigente), AutoridadCargaMasiva.Acotada);

        resultado.Omitidos.Select(o => o.Fila).Should().Equal(2, 3, 4, 5, 6, 7);
        if (cif == CifUno)
            resultado.Omitidos.First().Motivo.Should().Contain("fuera de tu ámbito");
        resultado.Omitidos.Skip(1).Select(o => o.Motivo).Should().Equal(
            MotivosDeOmision.ClienteConOtroCif(visible.RazonSocial), MotivosDeOmision.EmpresaConOtroCif(nombre),
            MotivosDeOmision.ClienteConOtroCif(nombre), MotivosDeOmision.EmpresaConOtroCif(visible.RazonSocial),
            MotivosDeOmision.EmpresaConOtroCif(nombre));
        resultado.Omitidos.Should().OnlyContain(o => !o.Motivo.Contains(ajena.RazonSocial) && !o.Motivo.Contains(CifUno));
        escenario.Relaciones.Cerradas.Should().BeEmpty();
        escenario.Relaciones.Agregadas.Should().BeEmpty();
        escenario.CentroRepositorio.Centros.Should().BeEmpty();
        (resultado.EmpresasActualizadas, resultado.TrabajadoresCreados).Should().Be((0, 0));
    }

    [Fact]
    public async Task Fusionar_omite_el_nombre_que_no_se_aplico_y_conserva_las_referencias_al_nombre_real()
    {
        const string declarado = "Nombre del archivo";
        var escenario = new EscenarioImportacionCombinada();
        var existente = Cliente(ClienteUnico, CifUno);
        escenario.EmpresaRepositorio.Empresas.AddRange([existente, new Empresa(EmpresaProveedora)]);
        escenario.Relaciones.Permitir = true;
        var plan = EscenarioImportacionCombinada.Plan(
            clientes: [new ClienteImportadoDto(declarado, CifUno, false, YaExiste: true, Fila: 2)],
            empresas: [new EmpresaCombinadaImportadaDto(EmpresaProveedora, [declarado], YaExiste: true, Fila: 3)],
            centros:
            [
                new CentroImportadoDto("Centro A", declarado.ToUpperInvariant(), EmpresaProveedora, null, null, null, null, YaExiste: false, Fila: 4),
                new CentroImportadoDto("Centro B", ClienteUnico, EmpresaProveedora, null, null, null, null, YaExiste: false, Fila: 5),
            ]);

        var resultado = await escenario.EjecutarAsync(plan);

        resultado.Omitidos.Select(o => (o.Hoja, o.Fila)).Should().Equal(("Empresas", 3), ("Centros", 4));
        resultado.Omitidos.Select(o => o.Motivo).Should().Equal(
            MotivosDeOmision.EmpresaDeFilaClienteSinImportar(declarado),
            MotivosDeOmision.EmpresaDeFilaClienteSinImportar(declarado.ToUpperInvariant()));
        escenario.Relaciones.Agregadas.Should().BeEmpty();
        escenario.CentroRepositorio.Centros.Should().ContainSingle().Which.Nombre.Should().Be("Centro B");
        existente.RazonSocial.Should().Be(ClienteUnico);
    }

    /// <summary>
    /// Si el análisis ya descartó la fila, el CIF de una Empresa fuera de cartera no puede cambiar el resultado.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_cartera_acotada_el_CIF_de_otra_que_no_se_ve_no_se_delata(bool esDeBaja)
    {
        var escenario = new EscenarioImportacionCombinada();
        var ajena = Cliente("Empresa ajena", CifUno);
        if (esDeBaja) ajena.MarcarComoEliminado(Guid.NewGuid());
        var sinCif = Cliente("Empresa B", CifDos);
        sinCif.Actualizar(sinCif.RazonSocial, null);
        var propia = new Empresa(EmpresaProveedora);
        escenario.EmpresaRepositorio.Empresas.AddRange([ajena, sinCif, propia]);
        var plan = EscenarioImportacionCombinada.Plan(
            centros: [new CentroImportadoDto("Centro A", sinCif.RazonSocial, EmpresaProveedora, null, null, null, null, YaExiste: false, Fila: 4)],
            clientesOmitidos: [new ClienteOmitidoDto(sinCif.RazonSocial, CifUno)]);

        var resultado = await escenario.EjecutarAsync(plan, alcance: CarteraDe(sinCif, propia), autoridad: AutoridadCargaMasiva.Acotada);

        resultado.Omitidos.Should().BeEmpty();
        escenario.CentroRepositorio.Centros.Should().ContainSingle().Which.ClienteId.Should().Be(sinCif.Id);
    }

    /// <summary>Una Empresa fuera del ámbito da el motivo de siempre, tenga o no el archivo su CIF.</summary>
    [Fact]
    public async Task Con_cartera_acotada_una_Empresa_que_no_se_ve_no_da_el_motivo_del_CIF()
    {
        var escenario = new EscenarioImportacionCombinada();
        var ajena = Cliente("Empresa ajena", CifDos);
        var visible = Cliente(ClienteUnico, CifUno);
        escenario.EmpresaRepositorio.Empresas.AddRange([ajena, visible]);
        var plan = EscenarioImportacionCombinada.Plan(
            empresas: [new EmpresaCombinadaImportadaDto(ajena.RazonSocial, [], YaExiste: true, Fila: 3)],
            clientesOmitidos: [new ClienteOmitidoDto(ajena.RazonSocial, CifLibre)]);

        var resultado = await escenario.EjecutarAsync(plan, alcance: CarteraDe(visible), autoridad: AutoridadCargaMasiva.Acotada);

        resultado.Omitidos.Should().ContainSingle().Which.Motivo.Should().Contain("fuera de tu ámbito");
    }

    /// <summary>El titular del CIF se ve como Empresa aunque no esté en la lista de Clientes de quien carga.</summary>
    [Fact]
    public async Task Con_cartera_acotada_el_CIF_de_otra_que_se_ve_solo_como_Empresa_si_cuenta()
    {
        var escenario = new EscenarioImportacionCombinada();
        var titular = Cliente("Empresa A", CifUno);
        var sinCif = Cliente("Empresa B", CifDos);
        sinCif.Actualizar(sinCif.RazonSocial, null);
        escenario.EmpresaRepositorio.Empresas.AddRange([titular, sinCif]);
        var plan = EscenarioImportacionCombinada.Plan(
            empresas: [new EmpresaCombinadaImportadaDto(sinCif.RazonSocial, [], YaExiste: true, Fila: 3)],
            clientesOmitidos: [new ClienteOmitidoDto(sinCif.RazonSocial, CifUno)]);
        var alcance = new CaeManager.Application.Tests.Clientes.AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            clienteIdsVisibles: [sinCif.Id], empresaIdsParaGestion: [titular.Id, sinCif.Id], centroIdsParaGestion: [], trabajadorIdsVisibles: []);

        var resultado = await escenario.EjecutarAsync(plan, alcance: alcance, autoridad: AutoridadCargaMasiva.Acotada);

        resultado.Omitidos.Should().ContainSingle().Which.Motivo.Should().Be(MotivosDeOmision.EmpresaConOtroCif(sinCif.RazonSocial));
    }

    /// <summary>El Cliente citado no tiene CIF en el sistema y el que le da la fila omitida es de una Empresa dada de baja.</summary>
    [Fact]
    public async Task Una_fila_omitida_con_el_CIF_de_una_Empresa_de_baja_no_cierra_Relaciones_ni_crea_Centros()
    {
        var (escenario, _, _, citado) = ConUnaRelacionVigente();
        citado.Actualizar(citado.RazonSocial, null);
        var deBaja = Cliente("Empresa de baja", "A58818501");
        deBaja.MarcarComoEliminado(Guid.NewGuid());
        escenario.EmpresaRepositorio.Empresas.Add(deBaja);
        var plan = EscenarioImportacionCombinada.Plan(
            centros: [new CentroImportadoDto("Centro A", citado.RazonSocial, EmpresaProveedora, null, null, null, null, YaExiste: false, Fila: 4)],
            empresas: [new EmpresaCombinadaImportadaDto(EmpresaProveedora, [citado.RazonSocial], YaExiste: true, Fila: 3)],
            clientesOmitidos: [new ClienteOmitidoDto(citado.RazonSocial, "A58818501")]);
        var soloCentros = plan with { OperacionId = Guid.NewGuid(), Empresas = [] };

        var resultado = await escenario.EjecutarAsync(plan, reemplazar: true);
        var resultadoSoloCentros = await escenario.EjecutarAsync(soloCentros, reemplazar: true);

        escenario.Relaciones.Cerradas.Should().BeEmpty();
        escenario.Relaciones.Agregadas.Should().BeEmpty();
        escenario.CentroRepositorio.Centros.Should().BeEmpty();
        resultado.Omitidos.Select(o => (o.Hoja, o.Fila)).Should().Equal(("Empresas", 3), ("Centros", 4));
        resultadoSoloCentros.Omitidos.Select(o => (o.Hoja, o.Fila)).Should().Equal(("Centros", 4));
    }

    /// <summary>Que la fila de Clientes se omita no impide citar al Cliente si el CIF es el suyo o si en el sistema no tiene ninguno.</summary>
    [Theory]
    [InlineData(CifDos)]
    [InlineData(null)]
    public async Task Una_fila_omitida_con_el_CIF_del_propio_Cliente_no_impide_citarlo(string? cifEnElSistema)
    {
        var escenario = new EscenarioImportacionCombinada();
        var cliente = Cliente("Empresa B", CifDos);
        if (cifEnElSistema is null) cliente.Actualizar(cliente.RazonSocial, null);
        escenario.EmpresaRepositorio.Empresas.AddRange([new Empresa(EmpresaProveedora), cliente]);
        var plan = EscenarioImportacionCombinada.Plan(
            centros: [new CentroImportadoDto("Centro A", cliente.RazonSocial, EmpresaProveedora, null, null, null, null, YaExiste: false, Fila: 4)],
            clientesOmitidos: [new ClienteOmitidoDto(cliente.RazonSocial, CifDos)]);

        var resultado = await escenario.EjecutarAsync(plan, reemplazar: true);

        resultado.Omitidos.Should().BeEmpty();
        escenario.CentroRepositorio.Centros.Should().ContainSingle().Which.ClienteId.Should().Be(cliente.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_Centro_y_un_Trabajador_de_otra_Empresa_no_se_modifican(bool reemplazar)
    {
        var escenario = new EscenarioImportacionCombinada();
        var propia = new Empresa(EmpresaProveedora);
        var otra = Empresa.CrearComoSubcontrata("Empresa B", CifDos, nivelServicio: "Estándar");
        var cliente = Cliente(ClienteUnico, CifUno);
        escenario.EmpresaRepositorio.Empresas.AddRange([propia, otra, cliente]);
        var centro = new Centro(cliente.Id, propia.Id, "Centro A");
        var trabajador = CaeManager.Domain.Trabajadores.Trabajador.DeEmpresa(propia.Id, "Ana", "Prueba", "12345678Z");
        escenario.CentrosContexto.ListaCentros.Add(centro);
        escenario.TrabajadoresContexto.ListaTrabajadores.Add(trabajador);
        var plan = EscenarioImportacionCombinada.Plan(
            centros: [new CentroImportadoDto("Centro A", ClienteUnico, otra.RazonSocial, "C-1", "Calle 1", null, null, YaExiste: true, Fila: 2)],
            trabajadores: [new TrabajadorImportadoDto(otra.RazonSocial, "Ana", "Prueba", "12345678Z", null, "ana@example.org", YaExiste: true, Fila: 3)]);

        var resultado = await escenario.EjecutarAsync(plan, reemplazar);

        (centro.CodigoCentro, centro.Direccion, trabajador.Email).Should().Be((null, null, null));
        (resultado.CentrosActualizados, resultado.TrabajadoresActualizados).Should().Be((0, 0));
        resultado.Omitidos.Select(o => (o.Hoja, o.Fila)).Should().Equal(("Centros", 2), ("Trabajadores", 3));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_Trabajador_de_Subcontrata_solo_se_actualiza_si_la_fila_cita_su_Subcontrata(bool citaLaSuya)
    {
        var escenario = new EscenarioImportacionCombinada();
        var suya = Empresa.CrearComoSubcontrata("Subcontrata A", CifUno, nivelServicio: "Estándar");
        var otra = Empresa.CrearComoSubcontrata("Subcontrata B", CifDos, nivelServicio: "Estándar");
        escenario.EmpresaRepositorio.Empresas.AddRange([suya, otra]);
        var trabajador = CaeManager.Domain.Trabajadores.Trabajador.DeSubcontrata(suya.Id, "Ana", "Prueba", "12345678Z");
        escenario.TrabajadoresContexto.ListaTrabajadores.Add(trabajador);
        var plan = EscenarioImportacionCombinada.Plan(trabajadores:
            [new TrabajadorImportadoDto((citaLaSuya ? suya : otra).RazonSocial, "Ana", "Prueba", "12345678Z", null, "ana@example.org", YaExiste: true, Fila: 2)]);

        var resultado = await escenario.EjecutarAsync(plan);

        trabajador.Email.Should().Be(citaLaSuya ? "ana@example.org" : null);
        resultado.Omitidos.Should().HaveCount(citaLaSuya ? 0 : 1);
    }

    /// <summary>El Cliente que se cita no tiene CIF en el sistema y el que le da el archivo es de otro.</summary>
    [Fact]
    public async Task Un_Cliente_sin_CIF_no_se_resuelve_si_el_archivo_le_da_el_de_otro_Cliente()
    {
        var escenario = new EscenarioImportacionCombinada();
        var sinCif = Cliente("Empresa B", CifDos);
        sinCif.Actualizar(sinCif.RazonSocial, null);
        escenario.EmpresaRepositorio.Empresas.AddRange([new Empresa(EmpresaProveedora), Cliente("Empresa A", CifUno), sinCif]);
        var plan = EscenarioImportacionCombinada.Plan(
            centros: [new CentroImportadoDto("Centro A", sinCif.RazonSocial, EmpresaProveedora, null, null, null, null, YaExiste: false, Fila: 4)],
            clientesOmitidos: [new ClienteOmitidoDto(sinCif.RazonSocial, CifUno)]);

        var resultado = await escenario.EjecutarAsync(plan);

        escenario.CentroRepositorio.Centros.Should().BeEmpty();
        resultado.Omitidos.Should().ContainSingle().Which.Hoja.Should().Be("Centros");
    }

    [Fact]
    public async Task Los_CIF_y_las_razones_sociales_de_la_hoja_se_comprueban_en_una_sola_lectura()
    {
        var escenario = new EscenarioImportacionCombinada();
        escenario.EmpresaRepositorio.Empresas.Add(Cliente("Empresa A", CifUno));
        var plan = EscenarioImportacionCombinada.Plan(clientes:
        [
            new ClienteImportadoDto("Empresa A", CifUno, true, YaExiste: true, Fila: 2),
            new ClienteImportadoDto("Empresa B", CifDos, false, YaExiste: false, Fila: 3, Cnae: "43.21", OrganizacionSpa: "No tiene SPA"),
        ]);

        var resultado = await escenario.EjecutarAsync(plan, reemplazar: true);

        resultado.ClientesActualizados.Should().Be(1);
        resultado.ClientesCreados.Should().Be(1);
        escenario.EmpresaRepositorio.ConsultasDeDuplicadoUnitarias.Should().Be(0);
        escenario.EmpresaRepositorio.LecturasDeIdentidades.Should().Be(1);
    }

    /// <summary>
    /// El análisis ya dejó fuera del plan un nombre que no encontró. Lo que falta en la fila no es una baja: la Empresa se
    /// actualiza con los Clientes que sí se encontraron, sus Relaciones Empresariales vigentes siguen y el resultado lo dice.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_Reemplazar_un_Cliente_descartado_al_analizar_conserva_las_Relaciones_Empresariales_y_lo_dice(bool citaUnoNuevo)
    {
        var (escenario, _, vigente, nuevo) = ConUnaRelacionVigente();
        var plan = EscenarioImportacionCombinada.Plan(empresas:
            [new EmpresaCombinadaImportadaDto(EmpresaProveedora, citaUnoNuevo ? [nuevo.RazonSocial] : [], YaExiste: true, Fila: 2, [ClienteDescartado])]);

        var resultado = await escenario.EjecutarAsync(plan, reemplazar: true);

        escenario.Relaciones.Cerradas.Should().BeEmpty("el archivo cita un Cliente que no se encontró: la ausencia no es una baja");
        Guid[] agregadas = citaUnoNuevo ? [nuevo.Id] : [];
        escenario.Relaciones.Agregadas.Select(a => a.ClienteId).Should().Equal(agregadas);
        resultado.EmpresasActualizadas.Should().Be(citaUnoNuevo ? 1 : 0);
        resultado.Omitidos.Should().BeEmpty("la fila entra; solo se descarta la asociación");
        var aviso = resultado.Advertencias.Should().ContainSingle().Subject;
        (aviso.Hoja, aviso.Fila, aviso.Descripcion).Should().Be(("Empresas", 2, EmpresaProveedora));
        aviso.Motivo.Should().Contain("No se cerró ninguna").And.Contain(ClienteDescartado).And.NotContain(vigente.RazonSocial);
    }

    [Fact]
    public async Task Con_Reemplazar_y_todos_los_Clientes_encontrados_se_cierra_la_Relacion_Empresarial_que_la_celda_no_nombra()
    {
        var (escenario, proveedora, vigente, nuevo) = ConUnaRelacionVigente();
        var plan = EscenarioImportacionCombinada.Plan(empresas:
            [new EmpresaCombinadaImportadaDto(EmpresaProveedora, [nuevo.RazonSocial], YaExiste: true, Fila: 2, [], [vigente.Id])]);

        var resultado = await escenario.EjecutarAsync(plan, reemplazar: true);

        escenario.Relaciones.Cerradas.Should().Equal((proveedora.Id, vigente.Id));
        resultado.Advertencias.Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_Reemplazar_un_Cliente_descartado_al_analizar_no_anade_otro_aviso_porque_nunca_se_cierra_nada()
    {
        var (escenario, _, _, nuevo) = ConUnaRelacionVigente();
        var plan = EscenarioImportacionCombinada.Plan(empresas:
            [new EmpresaCombinadaImportadaDto(EmpresaProveedora, [nuevo.RazonSocial], YaExiste: true, Fila: 2, [ClienteDescartado])]);

        var resultado = await escenario.EjecutarAsync(plan, reemplazar: false);

        escenario.Relaciones.Cerradas.Should().BeEmpty();
        resultado.EmpresasActualizadas.Should().Be(1);
        resultado.Advertencias.Should().BeEmpty();
    }

    private static (EscenarioImportacionCombinada Escenario, Empresa Proveedora, Empresa Vigente, Empresa Nuevo) ConUnaRelacionVigente()
    {
        var escenario = new EscenarioImportacionCombinada();
        var proveedora = new Empresa(EmpresaProveedora);
        var vigente = Cliente(ClienteUnico, CifUno);
        var nuevo = Cliente("Cliente Nuevo S.A.", CifDos);
        escenario.EmpresaRepositorio.Empresas.AddRange([proveedora, vigente, nuevo]);
        escenario.RelacionesExistentes.Add(RelacionEmpresarial.Crear(proveedora.Id, vigente.Id, DateTime.UtcNow));
        escenario.Relaciones.Permitir = true;
        return (escenario, proveedora, vigente, nuevo);
    }

    [Fact]
    public async Task Una_Empresa_nueva_cuya_fila_cita_un_Cliente_ambiguo_no_se_crea()
    {
        var escenario = ConDosClientesHomonimos(out _, out _);
        var antes = escenario.EmpresaRepositorio.Empresas.Count;
        var plan = EscenarioImportacionCombinada.Plan(empresas:
            [new EmpresaCombinadaImportadaDto("Empresa Nueva S.L.", ["Acme S.L."], YaExiste: false, Fila: 2)]);

        var resultado = await escenario.EjecutarAsync(plan, reemplazar: true);

        escenario.EmpresaRepositorio.Empresas.Should().HaveCount(antes);
        resultado.EmpresasCreadas.Should().Be(0);
        resultado.Omitidos.Should().ContainSingle().Which.Motivo.Should().Contain("Hay varios Clientes empresariales");
    }

    [Fact]
    public async Task La_hoja_Clientes_con_los_dos_CIF_homonimos_no_deja_que_gane_la_ultima_fila()
    {
        var escenario = ConDosClientesHomonimos(out _, out _);
        var plan = EscenarioImportacionCombinada.Plan(
            clientes:
            [
                new ClienteImportadoDto("Acme S.L.", CifUno, false, YaExiste: true, Fila: 2),
                new ClienteImportadoDto("ACME S.L.", CifDos, false, YaExiste: true, Fila: 3),
            ],
            centros: [new CentroImportadoDto("Planta Norte", "Acme S.L.", EmpresaProveedora, null, null, null, null, YaExiste: false, Fila: 4)]);

        var resultado = await escenario.EjecutarAsync(plan);

        resultado.CentrosCreados.Should().Be(0);
        escenario.CentroRepositorio.Centros.Should().BeEmpty("el Centro no puede colgar del último Cliente que la hoja nombró");
        resultado.Omitidos.Should().ContainSingle().Which.Motivo.Should().Contain("Hay varios Clientes empresariales");
    }

    [Fact]
    public async Task La_hoja_Clientes_que_identifica_por_CIF_desambigua_el_nombre_que_declara()
    {
        var escenario = ConDosClientesHomonimos(out var acme, out _);
        var plan = EscenarioImportacionCombinada.Plan(
            clientes: [new ClienteImportadoDto("Acme S.L.", CifUno, false, YaExiste: true, Fila: 2)],
            centros: [new CentroImportadoDto("Planta Norte", "Acme S.L.", EmpresaProveedora, null, null, null, null, YaExiste: false, Fila: 3)]);

        var resultado = await escenario.EjecutarAsync(plan);

        resultado.Omitidos.Should().BeEmpty();
        resultado.CentrosCreados.Should().Be(1);
        escenario.CentroRepositorio.Centros.Should().ContainSingle().Which.ClienteId.Should().Be(acme.Id);
    }

    [Fact]
    public async Task Un_nombre_declarado_en_la_hoja_Clientes_no_pisa_a_otro_Cliente_existente_que_ya_lo_llevaba()
    {
        // Fusionar no renombra: el Cliente de CifUno sigue llamándose "Antiguo S.L." aunque el archivo lo llame "Nuevo S.L.",
        // y otro Cliente existente ya se llama "Nuevo S.L.". El nombre no puede resolverse en silencio a ninguno de los dos.
        var escenario = new EscenarioImportacionCombinada();
        escenario.EmpresaRepositorio.Empresas.Add(Cliente("Antiguo S.L.", CifUno));
        escenario.EmpresaRepositorio.Empresas.Add(Cliente("Nuevo S.L.", CifDos));
        escenario.EmpresaRepositorio.Empresas.Add(new Empresa(EmpresaProveedora));
        var plan = EscenarioImportacionCombinada.Plan(
            clientes: [new ClienteImportadoDto("Nuevo S.L.", CifUno, false, YaExiste: true, Fila: 2)],
            centros: [new CentroImportadoDto("Planta Norte", "Nuevo S.L.", EmpresaProveedora, null, null, null, null, YaExiste: false, Fila: 3)]);

        var resultado = await escenario.EjecutarAsync(plan);

        resultado.CentrosCreados.Should().Be(0);
        resultado.Omitidos.Should().ContainSingle().Which.Motivo.Should().Contain("Hay varios Clientes empresariales");
    }

    [Fact]
    public async Task Dos_Centros_existentes_del_mismo_Cliente_que_solo_difieren_en_mayusculas_omiten_la_fila_y_no_abortan()
    {
        var escenario = new EscenarioImportacionCombinada();
        var cliente = Cliente(ClienteUnico, CifUno);
        var proveedora = new Empresa(EmpresaProveedora);
        escenario.EmpresaRepositorio.Empresas.Add(cliente);
        escenario.EmpresaRepositorio.Empresas.Add(proveedora);
        escenario.CentrosContexto.ListaCentros.Add(new Centro(cliente.Id, proveedora.Id, "Planta Norte"));
        escenario.CentrosContexto.ListaCentros.Add(new Centro(cliente.Id, proveedora.Id, "PLANTA NORTE"));
        var plan = EscenarioImportacionCombinada.Plan(centros:
        [
            new CentroImportadoDto("Planta Norte", ClienteUnico, EmpresaProveedora, null, null, null, null, YaExiste: true, Fila: 2),
            new CentroImportadoDto("Planta Sur", ClienteUnico, EmpresaProveedora, null, null, null, null, YaExiste: false, Fila: 3),
        ]);

        var resultado = await escenario.EjecutarAsync(plan);

        resultado.Omitidos.Should().ContainSingle().Which.Motivo.Should().Contain("Hay varios centros");
        resultado.CentrosCreados.Should().Be(1, "el resto del archivo sigue");
    }

    [Fact]
    public async Task Trabajador_con_DNI_en_la_Papelera_y_Empresa_inexistente_dice_Papelera_como_el_Importador_simple()
    {
        var escenario = new EscenarioImportacionCombinada();
        escenario.TrabajadorRepositorio.DnisEnPapelera.Add("12345678Z");
        var plan = EscenarioImportacionCombinada.Plan(trabajadores:
            [new TrabajadorImportadoDto("Empresa que no existe S.L.", "Lucía", "Fernández", "12345678Z", null, null, YaExiste: false, Hoja: "Trabajadores", Fila: 2)]);

        var resultado = await escenario.EjecutarAsync(plan);

        resultado.Omitidos.Should().ContainSingle().Which.Motivo.Should().Contain("Papelera");
    }

    [Fact]
    public async Task El_DNI_de_la_Combinada_se_compara_normalizado_con_la_Papelera()
    {
        var escenario = new EscenarioImportacionCombinada();
        escenario.EmpresaRepositorio.Empresas.Add(new Empresa(EmpresaProveedora));
        escenario.TrabajadorRepositorio.DnisEnPapelera.Add("12345678Z");
        var plan = EscenarioImportacionCombinada.Plan(trabajadores:
            [new TrabajadorImportadoDto(EmpresaProveedora, "Lucía", "Fernández", "1234-5678-z", null, null, YaExiste: false, Hoja: "Trabajadores", Fila: 2)]);

        var resultado = await escenario.EjecutarAsync(plan);

        resultado.Omitidos.Should().ContainSingle().Which.Motivo.Should().Contain("Papelera");
        resultado.TrabajadoresCreados.Should().Be(0);
    }
}
