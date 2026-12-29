using CaeManager.Application.Empresas;
using CaeManager.Application.Importacion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.RelacionesEmpresariales;
using CaeManager.Infrastructure.Importacion;
using ClosedXML.Excel;
using FluentAssertions;
using Xunit;

namespace CaeManager.IntegrationTests.Importacion;

/// <summary>
/// Invariante «nada se descarta en silencio» (Project-Hydra-Negocio/tecnico/IMPORTACION.md § 3 bis, DCR-12
/// B) sobre <see cref="ClosedXmlPlantillaCombinadaService.AnalizarAsync"/> —
/// auditada por REC-129. Las cuatro hojas comparten el salto silencioso de
/// la fila de ejemplo (probado una vez por hoja); "Contrato vigente hasta"
/// y "Fecha de nacimiento" son las dos pérdidas de dato reales que
/// encontró la medición: una fecha presente pero ilegible llegó a colapsarse
/// en <c>null</c> exactamente igual que una celda vacía, sin ningún registro
/// — la fila se importaba igual, pero el dato desaparecía sin traza. Quedan
/// registradas en <c>Advertencias</c> y no en <c>Omitidos</c>: la fila entra,
/// solo se pierde la fecha, y Omitidos es la lista de lo que no se importó
/// (lo que /importacion rotula "se omitirán"). Los dos tests comprueban las
/// dos mitades — el aviso aparece y Omitidos sigue vacío.
/// </summary>
public class ClosedXmlPlantillaCombinadaServiceTests
{
    private const string DniValido = "12345678Z";

    [Fact]
    public async Task Fila_de_ejemplo_de_Clientes_no_genera_ninguna_entrada_ni_se_importa()
    {
        var libro = NuevoLibroBase();
        var hoja = libro.Worksheets.Worksheet("Clientes");
        hoja.Cell(2, 1).Value = "EJEMPLO — Borra esta fila antes de importar";
        hoja.Cell(2, 2).Value = "B12345674";

        var plan = await AnalizarAsync(libro);

        plan.Omitidos.Should().BeEmpty();
        plan.Advertencias.Should().BeEmpty();
        plan.Clientes.Should().BeEmpty();
    }

    [Fact]
    public async Task Fila_de_ejemplo_de_Empresas_no_genera_ninguna_entrada_ni_se_importa()
    {
        var libro = NuevoLibroBase();
        var hoja = libro.Worksheets.Worksheet("Empresas");
        hoja.Cell(2, 1).Value = "EJEMPLO — Borra esta fila antes de importar";

        var plan = await AnalizarAsync(libro);

        plan.Omitidos.Should().BeEmpty();
        plan.Advertencias.Should().BeEmpty();
        plan.Empresas.Should().BeEmpty();
    }

    [Fact]
    public async Task Fila_de_ejemplo_de_Centros_no_genera_ninguna_entrada_ni_se_importa()
    {
        var libro = NuevoLibroBase();
        var hoja = libro.Worksheets.Worksheet("Centros");
        hoja.Cell(2, 1).Value = "EJEMPLO — Borra esta fila antes de importar";
        hoja.Cell(2, 2).Value = "Cliente Ejemplo S.A.";
        hoja.Cell(2, 3).Value = "Empresa Ejemplo S.L.";

        var plan = await AnalizarAsync(libro);

        plan.Omitidos.Should().BeEmpty();
        plan.Advertencias.Should().BeEmpty();
        plan.Centros.Should().BeEmpty();
    }

    [Fact]
    public async Task Fila_de_ejemplo_de_Trabajadores_no_genera_ninguna_entrada_ni_se_importa()
    {
        var libro = NuevoLibroBase();
        var hoja = libro.Worksheets.Worksheet("Trabajadores");
        hoja.Cell(2, 1).Value = "EJEMPLO — Borra esta fila antes de importar";
        hoja.Cell(2, 3).Value = DniValido;
        hoja.Cell(2, 4).Value = "Empresa Ejemplo S.L.";

        var plan = await AnalizarAsync(libro);

        plan.Omitidos.Should().BeEmpty();
        plan.Advertencias.Should().BeEmpty();
        plan.Trabajadores.Should().BeEmpty();
    }

    [Fact]
    public async Task Contrato_vigente_hasta_ilegible_no_bloquea_el_centro_y_queda_como_advertencia_nombrando_el_valor_bruto()
    {
        var libro = NuevoLibroBase();
        EscribirClienteValido(libro, fila: 2, razonSocial: "Cliente Norte S.A.");
        EscribirEmpresaValida(libro, fila: 2, razonSocial: "Empresa Sur S.L.");
        var hojaCentros = libro.Worksheets.Worksheet("Centros");
        hojaCentros.Cell(2, 1).Value = "Centro Norte";
        hojaCentros.Cell(2, 2).Value = "Cliente Norte S.A.";
        hojaCentros.Cell(2, 3).Value = "Empresa Sur S.L.";
        hojaCentros.Cell(2, 7).Value = "sin determinar"; // Columna 7: texto, no una fecha.

        var plan = await AnalizarAsync(libro);

        var centro = plan.Centros.Should().ContainSingle().Subject;
        centro.ContratoVigenteHasta.Should().BeNull();

        var advertencia = plan.Advertencias.Should().ContainSingle(a => a.Hoja == "Centros").Subject;
        advertencia.Fila.Should().Be(2);
        advertencia.Motivo.Should().Be("La fecha «sin determinar» en \"Contrato vigente hasta\" no se pudo interpretar; el centro se importó sin ese dato.");
        plan.Omitidos.Should().BeEmpty("el centro sí se importa: Omitidos es la lista de lo que no entró");
    }

    [Fact]
    public async Task Contrato_vigente_hasta_vacio_no_genera_ninguna_entrada_y_el_centro_se_importa()
    {
        var libro = NuevoLibroBase();
        EscribirClienteValido(libro, fila: 2, razonSocial: "Cliente Norte S.A.");
        EscribirEmpresaValida(libro, fila: 2, razonSocial: "Empresa Sur S.L.");
        var hojaCentros = libro.Worksheets.Worksheet("Centros");
        hojaCentros.Cell(2, 1).Value = "Centro Norte";
        hojaCentros.Cell(2, 2).Value = "Cliente Norte S.A.";
        hojaCentros.Cell(2, 3).Value = "Empresa Sur S.L.";
        // Columna 7 (Contrato vigente hasta) queda sin valor a propósito.

        var plan = await AnalizarAsync(libro);

        plan.Omitidos.Should().BeEmpty();
        plan.Advertencias.Should().BeEmpty();
        var centro = plan.Centros.Should().ContainSingle().Subject;
        centro.ContratoVigenteHasta.Should().BeNull();
    }

    [Fact]
    public async Task Fecha_de_nacimiento_ilegible_no_bloquea_al_trabajador_y_queda_como_advertencia_nombrando_el_valor_bruto()
    {
        var libro = NuevoLibroBase();
        EscribirEmpresaValida(libro, fila: 2, razonSocial: "Empresa Sur S.L.");
        var hojaTrabajadores = libro.Worksheets.Worksheet("Trabajadores");
        hojaTrabajadores.Cell(2, 1).Value = "Marta";
        hojaTrabajadores.Cell(2, 2).Value = "Ruiz";
        hojaTrabajadores.Cell(2, 3).Value = DniValido;
        hojaTrabajadores.Cell(2, 4).Value = "Empresa Sur S.L.";
        hojaTrabajadores.Cell(2, 5).Value = "hace treinta años"; // Columna 5: texto, no una fecha.

        var plan = await AnalizarAsync(libro);

        var trabajador = plan.Trabajadores.Should().ContainSingle().Subject;
        trabajador.FechaNacimiento.Should().BeNull();

        var advertencia = plan.Advertencias.Should().ContainSingle(a => a.Hoja == "Trabajadores").Subject;
        advertencia.Fila.Should().Be(2);
        advertencia.Motivo.Should().Be("La fecha de nacimiento «hace treinta años» no se pudo interpretar; el trabajador se importó sin ese dato.");
        plan.Omitidos.Should().BeEmpty("el trabajador sí se importa: Omitidos es la lista de lo que no entró");
    }

    [Fact]
    public async Task Fecha_de_nacimiento_vacia_no_genera_ninguna_entrada_y_el_trabajador_se_importa()
    {
        var libro = NuevoLibroBase();
        EscribirEmpresaValida(libro, fila: 2, razonSocial: "Empresa Sur S.L.");
        var hojaTrabajadores = libro.Worksheets.Worksheet("Trabajadores");
        hojaTrabajadores.Cell(2, 1).Value = "Marta";
        hojaTrabajadores.Cell(2, 2).Value = "Ruiz";
        hojaTrabajadores.Cell(2, 3).Value = DniValido;
        hojaTrabajadores.Cell(2, 4).Value = "Empresa Sur S.L.";
        // Columna 5 (fecha de nacimiento) queda sin valor a propósito.

        var plan = await AnalizarAsync(libro);

        plan.Omitidos.Should().BeEmpty();
        plan.Advertencias.Should().BeEmpty();
        var trabajador = plan.Trabajadores.Should().ContainSingle().Subject;
        trabajador.FechaNacimiento.Should().BeNull();
    }

    /// <summary>
    /// El documento del Trabajador es obligatorio y solo admite DNI, NIE o Pasaporte
    /// (<see cref="CaeManager.Domain.Trabajadores.CriterioDocumentoIdentidadTrabajador"/>): los marcadores que llegan en
    /// los Excel reales en lugar del número no crean un Trabajador y quedan omitidos con el motivo de su rama.
    /// </summary>
    [Theory]
    [InlineData("PENDIENTE", "debe llevar algún número")]
    [InlineData("SIN DNI", "no puede llevar espacios")]
    [InlineData("X1234567A", "La letra de control del NIE no es válida: debería ser L")]
    public async Task Trabajador_con_un_marcador_en_lugar_del_documento_queda_omitido_con_su_motivo(string documento, string motivo)
    {
        var libro = NuevoLibroBase();
        EscribirEmpresaValida(libro, fila: 2, razonSocial: "Empresa Sur S.L.");
        EscribirTrabajador(libro, fila: 2, documento);

        var plan = await AnalizarAsync(libro);

        var omitido = plan.Omitidos.Should().ContainSingle(o => o.Hoja == "Trabajadores").Subject;
        omitido.Fila.Should().Be(2);
        omitido.Descripcion.Should().Contain(documento);
        omitido.Motivo.Should().Contain(motivo);
        plan.Trabajadores.Should().BeEmpty();
    }

    /// <summary>Sin forma de DNI ni de NIE, el documento se importa como Pasaporte y la fila lo avisa.</summary>
    [Fact]
    public async Task Documento_sin_forma_de_DNI_ni_NIE_se_importa_como_Pasaporte_con_aviso()
    {
        var libro = NuevoLibroBase();
        EscribirEmpresaValida(libro, fila: 2, razonSocial: "Empresa Sur S.L.");
        EscribirTrabajador(libro, fila: 2, "ab-123.4567");

        var plan = await AnalizarAsync(libro);

        plan.Omitidos.Should().BeEmpty();
        plan.Trabajadores.Should().ContainSingle().Which.Dni.Should().Be("AB1234567");
        var aviso = plan.Advertencias.Should().ContainSingle(a => a.Hoja == "Trabajadores").Subject;
        aviso.Fila.Should().Be(2);
        aviso.Motivo.Should().Contain(CaeManager.Domain.Trabajadores.CriterioDocumentoIdentidadTrabajador.AvisoPasaporte);
    }

    private static void EscribirTrabajador(XLWorkbook libro, int fila, string documento)
    {
        var hojaTrabajadores = libro.Worksheets.Worksheet("Trabajadores");
        hojaTrabajadores.Cell(fila, 1).Value = "Marta";
        hojaTrabajadores.Cell(fila, 2).Value = "Ruiz";
        hojaTrabajadores.Cell(fila, 3).Value = documento;
        hojaTrabajadores.Cell(fila, 4).Value = "Empresa Sur S.L.";
    }

    /// <summary>
    /// Mismo defecto que en la Plantilla de Clientes empresariales y en la importación CAE
    /// completa: la hoja "Centros" resuelve su columna "Cliente" contra
    /// CUALQUIER Empresa existente por nombre, pero la escritura
    /// (EjecutarImportacionCombinadaCommandHandler) solo indexa
    /// <c>clientesIdPorRazonSocial</c> desde Clientes reales (Cif != null,
    /// creados vía <c>CrearComoCliente</c>) — una Subcontrata homónima no
    /// puede hacer que la fila "encuentre" un cliente que no es tal, para
    /// acabar omitida igualmente al confirmar sin que el análisis lo avisara.
    /// </summary>
    [Fact]
    public async Task Centro_cuyo_Cliente_referenciado_es_una_Empresa_que_no_es_Cliente_empresarial_se_omite()
    {
        var libro = NuevoLibroBase();
        EscribirEmpresaValida(libro, fila: 2, razonSocial: "Empresa Sur S.L.");
        var hojaCentros = libro.Worksheets.Worksheet("Centros");
        hojaCentros.Cell(2, 1).Value = "Centro Norte";
        hojaCentros.Cell(2, 2).Value = "Subcontrata Homónima S.L.";
        hojaCentros.Cell(2, 3).Value = "Empresa Sur S.L.";

        var empresas = new EmpresasQueryContextFalso();
        empresas.ListaEmpresas.Add(new Empresa("Subcontrata Homónima S.L.")); // EsCritico == null: no es Cliente.

        var plan = await AnalizarAsync(libro, empresas);

        plan.Centros.Should().BeEmpty();
        var omitido = plan.Omitidos.Should().ContainSingle(o => o.Hoja == "Centros").Subject;
        omitido.Motivo.Should().Contain("No se encontró el Cliente");
    }

    /// <summary>En las cuatro hojas, la fila en blanco se salta sin decir nada, la que trae datos sin nombre se omite con su motivo y lo de debajo se lee.</summary>
    [Fact]
    public async Task Cada_hoja_se_lee_mas_alla_de_una_fila_en_blanco_y_omite_la_que_no_trae_nombre()
    {
        var libro = NuevoLibroBase();
        EscribirClienteValido(libro, fila: 2, "Cliente Norte S.A.");
        libro.Worksheets.Worksheet("Clientes").Cell(3, 1).Value = "   ";
        libro.Worksheets.Worksheet("Clientes").Cell(4, 2).Value = "P1234567D";
        EscribirClienteValido(libro, fila: 5, "Cliente Sur S.A.");
        libro.Worksheets.Worksheet("Clientes").Cell(5, 2).Value = "A58818501";

        EscribirEmpresaValida(libro, fila: 2, "Empresa Sur S.L.");
        libro.Worksheets.Worksheet("Empresas").Cell(4, 2).Value = "Cliente Norte S.A.";
        EscribirEmpresaValida(libro, fila: 5, "Empresa Este S.L.");

        EscribirCentro(libro, fila: 2, "Planta Norte");
        EscribirCentro(libro, fila: 4, nombre: null);
        EscribirCentro(libro, fila: 5, "Planta Sur");

        EscribirTrabajador(libro, fila: 2, DniValido);
        libro.Worksheets.Worksheet("Trabajadores").Cell(4, 3).Value = "11111111H";
        EscribirTrabajador(libro, fila: 5, "99999999R");

        var plan = await AnalizarAsync(libro);

        plan.Clientes.Select(c => c.Fila).Should().Equal(2, 5);
        plan.Empresas.Select(e => e.Fila).Should().Equal(2, 5);
        plan.Centros.Select(c => c.Fila).Should().Equal(2, 5);
        plan.Trabajadores.Select(t => t.Fila).Should().Equal(2, 5);
        plan.Omitidos.Select(o => (o.Hoja, o.Fila)).Should().Equal(("Clientes", 4), ("Empresas", 4), ("Centros", 4), ("Trabajadores", 4));
        plan.Omitidos.Should().OnlyContain(o => o.Motivo.StartsWith("Falta") && o.Descripcion.Length > 0);
    }

    /// <summary>
    /// Un campo que no cabe omite su fila con un motivo que lo nombra, y la fila siguiente entra: también cuando repite la
    /// clave de la omitida, que no llegó a ocuparla.
    /// </summary>
    [Theory]
    [InlineData("Clientes", 1, "Razón social", 200)]
    [InlineData("Empresas", 1, "Razón social", 200)]
    [InlineData("Centros", 1, "Nombre", 200)]
    [InlineData("Centros", 4, "Código", 50)]
    [InlineData("Centros", 5, "Dirección", 300)]
    [InlineData("Centros", 6, "Contacto", 500)]
    [InlineData("Trabajadores", 1, "Nombre", 100)]
    [InlineData("Trabajadores", 2, "Apellidos", 150)]
    [InlineData("Trabajadores", 6, "Email", 200)]
    public async Task Un_campo_demasiado_largo_omite_solo_su_fila_y_nombra_el_campo(string hoja, int columna, string campo, int maximo)
    {
        var libro = NuevoLibroBase();
        EscribirClienteValido(libro, fila: 2, "Cliente Norte S.A.");
        EscribirEmpresaValida(libro, fila: 2, "Empresa Sur S.L.");
        if (hoja == "Clientes") EscribirClienteValido(libro, fila: 4, "Cliente Norte S.A.");
        libro.Worksheets.Worksheet("Clientes").Cell(hoja == "Clientes" ? 2 : 9, 2).Value = hoja == "Clientes" ? "B12345674" : Blank.Value;
        if (hoja == "Empresas") EscribirEmpresaValida(libro, fila: 4, "Empresa Sur S.L.");
        if (hoja == "Centros") { EscribirCentro(libro, 2, "Planta Norte"); EscribirCentro(libro, 4, "Planta Norte"); }
        if (hoja == "Trabajadores") { EscribirTrabajador(libro, 2, DniValido); EscribirTrabajador(libro, 4, DniValido); }
        libro.Worksheets.Worksheet(hoja).Cell(2, columna).Value = new string('A', maximo + 1);

        var plan = await AnalizarAsync(libro);

        var omitido = plan.Omitidos.Should().ContainSingle().Subject;
        (omitido.Hoja, omitido.Fila).Should().Be((hoja, 2));
        omitido.Motivo.Should().Be($"«{campo}» supera los {maximo} caracteres permitidos.");
        omitido.Descripcion.Length.Should().BeLessThan(200);
        IEnumerable<int> filas = hoja switch
        {
            "Clientes" => plan.Clientes.Select(c => c.Fila),
            "Empresas" => plan.Empresas.Select(e => e.Fila),
            "Centros" => plan.Centros.Select(c => c.Fila),
            _ => plan.Trabajadores.Select(t => t.Fila),
        };
        filas.Should().Equal(4);
    }

    [Fact]
    public async Task Un_campo_con_la_longitud_maxima_exacta_se_importa()
    {
        var libro = NuevoLibroBase();
        EscribirClienteValido(libro, fila: 2, "Cliente Norte S.A.");
        EscribirEmpresaValida(libro, fila: 2, "Empresa Sur S.L.");
        EscribirCentro(libro, 2, "Planta Norte");
        libro.Worksheets.Worksheet("Centros").Cell(2, 5).Value = new string('A', 300);

        var plan = await AnalizarAsync(libro);

        plan.Omitidos.Should().BeEmpty();
        plan.Centros.Should().ContainSingle();
    }

    /// <summary>El plan lleva los Clientes citados que no se encontraron, y el aviso dice lo que eso cambia con «Reemplazar».</summary>
    [Fact]
    public async Task Un_Cliente_citado_que_no_se_encuentra_viaja_como_descartado_y_el_aviso_dice_que_no_se_cierra_nada()
    {
        var libro = NuevoLibroBase();
        EscribirClienteValido(libro, fila: 2, "Cliente Norte S.A.");
        EscribirEmpresaValida(libro, fila: 2, "Empresa Sur S.L.");
        libro.Worksheets.Worksheet("Empresas").Cell(2, 2).Value = "Cliente Norte S.A.;Cliente Nrote S.A.";
        var empresas = new EmpresasQueryContextFalso();
        empresas.ListaEmpresas.Add(new Empresa("Empresa Sur S.L."));

        var plan = await AnalizarAsync(libro, empresas);

        var empresa = plan.Empresas.Should().ContainSingle().Subject;
        empresa.ClientesAsociados.Should().Equal("Cliente Norte S.A.");
        empresa.ClientesDescartados.Should().Equal("Cliente Nrote S.A.");
        plan.Omitidos.Should().BeEmpty();
        plan.Advertencias.Should().ContainSingle().Which.Motivo.Should()
            .Contain("se omitió esta asociación").And.Contain("Con «Reemplazar» no se cierra ninguna");
    }

    /// <summary>
    /// La segunda fila de una misma Empresa se omite por duplicada, pero los Clientes que cita siguen en el archivo: no
    /// pueden contar como quitados. Si no cita ninguno distinto, no cambia nada.
    /// </summary>
    [Theory]
    [InlineData("Cliente Sur S.A.", new[] { "Cliente Sur S.A." })]
    [InlineData("Cliente Norte S.A.", new string[0])]
    public async Task Los_Clientes_de_una_fila_de_Empresa_duplicada_viajan_como_descartados(string citados, string[] descartados)
    {
        var libro = NuevoLibroBase();
        EscribirClienteValido(libro, fila: 2, "Cliente Norte S.A.");
        EscribirClienteValido(libro, fila: 3, "Cliente Sur S.A.");
        libro.Worksheets.Worksheet("Clientes").Cell(3, 2).Value = "A58818501";
        EscribirEmpresaValida(libro, fila: 2, "Empresa Sur S.L.");
        libro.Worksheets.Worksheet("Empresas").Cell(2, 2).Value = "Cliente Norte S.A.";
        EscribirEmpresaValida(libro, fila: 3, "EMPRESA SUR S.L.");
        libro.Worksheets.Worksheet("Empresas").Cell(3, 2).Value = citados;

        var plan = await AnalizarAsync(libro);

        var empresa = plan.Empresas.Should().ContainSingle().Subject;
        empresa.ClientesAsociados.Should().Equal("Cliente Norte S.A.");
        empresa.ClientesDescartados.Should().Equal(descartados);
        plan.Omitidos.Should().ContainSingle().Which.Motivo.Should().Contain("Razón social duplicada");
    }

    /// <summary>
    /// Una fila de Empresas que solo trae Clientes puede ser la continuación de la de arriba: se omite, y sus Clientes no
    /// cuentan como quitados de esa Empresa. Si la de arriba no se leyó, no se atribuyen a ninguna.
    /// </summary>
    [Theory]
    [InlineData(false, new[] { "Cliente Sur S.A." })]
    [InlineData(true, new string[0])]
    public async Task Los_Clientes_de_una_fila_sin_razon_social_viajan_como_descartados_de_la_Empresa_de_arriba(bool hayOtraEnMedio, string[] descartados)
    {
        var libro = NuevoLibroBase();
        EscribirClienteValido(libro, fila: 2, "Cliente Norte S.A.");
        EscribirClienteValido(libro, fila: 3, "Cliente Sur S.A.");
        libro.Worksheets.Worksheet("Clientes").Cell(3, 2).Value = "A58818501";
        var hoja = libro.Worksheets.Worksheet("Empresas");
        EscribirEmpresaValida(libro, fila: 2, "Empresa Sur S.L.");
        hoja.Cell(2, 2).Value = "Cliente Norte S.A.";
        if (hayOtraEnMedio) hoja.Cell(3, 1).Value = new string('A', Empresa.LongitudMaximaRazonSocial + 1);
        else hoja.Cell(3, 2).Value = "Cliente Norte S.A."; // Una continuación que no aporta nada no corta la siguiente.
        hoja.Cell(4, 2).Value = "Cliente Sur S.A.";

        var plan = await AnalizarAsync(libro);

        var empresa = plan.Empresas.Should().ContainSingle().Subject;
        empresa.ClientesAsociados.Should().Equal("Cliente Norte S.A.");
        empresa.ClientesDescartados.Should().Equal(descartados);
        var omitido = plan.Omitidos.Single(o => o.Fila == 4);
        omitido.Motivo.Should().StartWith("Falta la razón social.");
        omitido.Motivo.Contains("no se cierra ninguna").Should().Be(!hayOtraEnMedio);
    }

    private static void EscribirCentro(XLWorkbook libro, int fila, string? nombre)
    {
        var hoja = libro.Worksheets.Worksheet("Centros");
        if (nombre is not null) hoja.Cell(fila, 1).Value = nombre;
        hoja.Cell(fila, 2).Value = "Cliente Norte S.A.";
        hoja.Cell(fila, 3).Value = "Empresa Sur S.L.";
    }

    /// <summary>
    /// Las columnas se leen por posición: con una de más, de menos o cambiada de sitio, la hoja no se lee. Si se leyera, una
    /// Empresa que ya existe quedaría en el plan sin Clientes, que con «Reemplazar» es la orden de cerrar sus Relaciones.
    /// </summary>
    [Theory]
    [InlineData("Clientes", 2)]
    [InlineData("Empresas", 1)]
    [InlineData("Empresas", 2)]
    [InlineData("Centros", 4)]
    [InlineData("Trabajadores", 5)]
    public async Task Una_hoja_con_las_columnas_desplazadas_no_se_lee_y_se_dice(string nombreHoja, int columna)
    {
        using var libro = LibroDePlantillaConDatos();
        libro.Worksheets.Worksheet(nombreHoja).Column(columna).InsertColumnsBefore(1);

        var plan = await AnalizarAsync(libro, ConEmpresasExistentes());

        FilasDe(plan, nombreHoja).Should().Be(0);
        plan.Omitidos.Where(o => o.Hoja == nombreHoja).Should().ContainSingle()
            .Which.Motivo.Should().Contain("columna");
    }

    [Fact]
    public async Task Con_las_columnas_en_su_sitio_las_cuatro_hojas_se_leen_aunque_cambie_la_aclaracion_del_rotulo()
    {
        using var libro = LibroDePlantillaConDatos();
        libro.Worksheets.Worksheet("Clientes").Cell(1, 3).Value = " critico * ";
        libro.Worksheets.Worksheet("Empresas").Cell(1, 2).Value = "CLIENTES ASOCIADOS";

        var plan = await AnalizarAsync(libro, ConEmpresasExistentes());

        plan.Omitidos.Should().BeEmpty();
        new[] { "Clientes", "Empresas", "Centros", "Trabajadores" }.Select(h => FilasDe(plan, h)).Should().Equal(1, 1, 1, 1);
        plan.Empresas.Single().ClientesAsociados.Should().Equal("Cliente Norte S.A.");
    }

    /// <summary>Cabecera intacta y un Cliente fuera de su columna, con o sin rótulo la añadida: no cuenta como quitado.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("Cliente 2")]
    public async Task Un_dato_fuera_de_las_columnas_de_Empresas_se_avisa_y_no_cierra_nada(string? rotulo)
    {
        using var libro = LibroDePlantillaConDatos();
        var hoja = libro.Worksheets.Worksheet("Empresas");
        if (rotulo is not null) hoja.Cell(1, 3).Value = rotulo;
        hoja.Cell(2, 2).Clear();
        hoja.Cell(2, 3).Value = "Cliente Norte S.A.";

        var plan = await AnalizarAsync(libro, ConEmpresasExistentes());

        var fila = plan.Empresas.Should().ContainSingle().Subject;
        fila.ClientesAsociados.Should().BeEmpty();
        fila.ClientesDescartados.Should().Equal("Cliente Norte S.A.");
        plan.Advertencias.Should().ContainSingle().Which.Fila.Should().Be(2);
    }

    /// <summary>
    /// Excel enseña el valor de una celda combinada en todas sus filas y lo guarda en la primera: para las demás Empresas no es
    /// una celda vacía. Vale igual combinada hacia abajo o con la razón social.
    /// </summary>
    [Theory]
    [InlineData("B2:B3", "Cliente Norte S.A.")]
    [InlineData("A3:B3", "Empresa Sur S.L.")]
    public async Task Una_celda_de_Clientes_combinada_se_avisa_y_no_cierra_nada(string rango, string descartado)
    {
        using var libro = LibroDePlantillaConDatos();
        var hoja = libro.Worksheets.Worksheet("Empresas");
        hoja.Cell(2, 1).Value = "Empresa Este S.L.";
        hoja.Cell(2, 2).Value = "Cliente Norte S.A.";
        hoja.Cell(3, 1).Value = "Empresa Sur S.L.";
        hoja.Range(rango).Merge();

        var plan = await AnalizarAsync(libro, ConEmpresasExistentes());

        plan.Empresas.Should().HaveCount(2);
        plan.Empresas[0].ClientesAsociados.Should().Equal("Cliente Norte S.A.");
        plan.Empresas[1].ClientesAsociados.Should().BeEmpty();
        plan.Empresas[1].ClientesDescartados.Should().Equal(descartado);
        plan.Advertencias.Should().Contain(a => a.Fila == 3 && a.Motivo.Contains("está combinada con otra"));
    }

    /// <summary>Lo mismo en una fila repetida de la Empresa o en la de debajo, que solo trae eso.</summary>
    [Theory]
    [InlineData("Empresa Sur S.L.", 1)]
    [InlineData(null, 0)]
    public async Task Un_dato_fuera_de_las_columnas_en_otra_fila_de_la_misma_Empresa_tampoco_cierra_nada(
        string? razonSocial, int omitidas)
    {
        using var libro = LibroDePlantillaConDatos();
        var hoja = libro.Worksheets.Worksheet("Empresas");
        if (razonSocial is not null) hoja.Cell(3, 1).Value = razonSocial;
        hoja.Cell(3, 3).Value = "Cliente Este S.A.";
        hoja.Cell(4, 3).Value = "Cliente Este S.A.";

        var plan = await AnalizarAsync(libro, ConEmpresasExistentes());

        plan.Empresas.Should().ContainSingle().Which.ClientesDescartados.Should().Equal("Cliente Este S.A.");
        plan.Omitidos.Should().HaveCount(omitidas);
        plan.Advertencias.Should().ContainSingle("un aviso por Empresa");
    }

    /// <summary>
    /// La hoja Clientes da otro nombre a un Cliente que ya existe con ese CIF: sus Centros se buscan por el que tiene en el
    /// sistema, y citarlo con los dos nombres es repetir el Centro.
    /// </summary>
    [Fact]
    public async Task Un_Centro_de_un_Cliente_que_el_archivo_renombra_consta_como_existente()
    {
        using var libro = LibroDePlantillaConDatos();
        libro.Worksheets.Worksheet("Clientes").Cell(2, 1).Value = "Cliente Norte Renovado S.A.";
        libro.Worksheets.Worksheet("Empresas").Cell(2, 2).Value = "Cliente Norte Renovado S.A.";
        EscribirCentro(libro, 3, "Centro Norte");
        libro.Worksheets.Worksheet("Centros").Cell(2, 2).Value = "Cliente Norte Renovado S.A.";
        var empresas = ConEmpresasExistentes();
        var centros = new CentrosQueryContextFalso();
        centros.ListaCentros.Add(new Centro(empresas.ListaEmpresas[1].Id, empresas.ListaEmpresas[0].Id, "Centro Norte"));

        var plan = await AnalizarAsync(libro, empresas, centros);

        plan.Centros.Should().ContainSingle().Which.YaExiste.Should().BeTrue();
        plan.Omitidos.Should().ContainSingle().Which.Should().Match<ItemImportacionDto>(o => o.Hoja == "Centros" && o.Fila == 3);
    }

    /// <summary>
    /// Dos Clientes cuyo nombre solo cambia en mayúsculas: la hoja Clientes dice por CIF a cuál se refiere el archivo, y el
    /// Centro del otro no cuenta como suyo. El que no está en ella queda en el plan con el Id al que lleva.
    /// </summary>
    [Theory]
    [InlineData("B12345674", true)]
    [InlineData("A58818501", false)]
    public async Task Un_Centro_se_busca_en_el_Cliente_que_dice_el_CIF(string cifDelArchivo, bool yaExiste)
    {
        using var libro = LibroDePlantillaConDatos();
        libro.Worksheets.Worksheet("Clientes").Cell(2, 2).Value = cifDelArchivo;
        var empresas = ConEmpresasExistentes();
        empresas.ListaEmpresas.Add(Empresa.CrearComoCliente("CLIENTE NORTE S.A.", "A58818501", esCritico: false, notas: null, ejecutivoUsuarioId: null));
        var centros = new CentrosQueryContextFalso();
        centros.ListaCentros.Add(new Centro(empresas.ListaEmpresas[1].Id, empresas.ListaEmpresas[0].Id, "Centro Norte"));

        var plan = await AnalizarAsync(libro, empresas, centros);

        plan.Centros.Should().ContainSingle().Which.YaExiste.Should().Be(yaExiste);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_plan_lleva_a_que_Cliente_del_sistema_se_refiere_cada_nombre_citado(bool hayOtroIgual)
    {
        using var libro = LibroDePlantillaConDatos();
        libro.Worksheets.Worksheet("Clientes").Row(2).Clear(XLClearOptions.Contents);
        var empresas = ConEmpresasExistentes();
        if (hayOtroIgual)
            empresas.ListaEmpresas.Add(Empresa.CrearComoCliente("CLIENTE NORTE S.A.", "A58818501", esCritico: false, notas: null, ejecutivoUsuarioId: null));

        var plan = await AnalizarAsync(libro, empresas);

        plan.ClientesCitados.Should().Equal(new Dictionary<string, Guid> { ["Cliente Norte S.A."] = hayOtroIgual ? Guid.Empty : empresas.ListaEmpresas[1].Id });
    }

    /// <summary>La hoja sin su cabecera y con un solo Cliente, en la primera fila, no pasa por vacía.</summary>
    [Fact]
    public async Task Un_Cliente_en_la_fila_de_los_rotulos_se_avisa()
    {
        using var libro = LibroDePlantillaConDatos();
        libro.Worksheets.Worksheet("Clientes").Row(1).Delete();

        var plan = await AnalizarAsync(libro, ConEmpresasExistentes());

        plan.Omitidos.Should().Contain(o => o.Hoja == "Clientes" && o.Descripcion == "Hoja completa");
        plan.Empresas.Should().BeEmpty();
    }

    /// <summary>Sin los CIF de la hoja Clientes, las demás se resolverían solo por nombre.</summary>
    [Fact]
    public async Task Si_la_hoja_Clientes_no_se_lee_no_se_lee_ninguna()
    {
        using var libro = LibroDePlantillaConDatos();
        libro.Worksheets.Worksheet("Clientes").Column(2).InsertColumnsBefore(1);

        var plan = await AnalizarAsync(libro, ConEmpresasExistentes());

        string[] hojas = ["Clientes", "Empresas", "Centros", "Trabajadores"];
        hojas.Select(h => FilasDe(plan, h)).Should().Equal(0, 0, 0, 0);
        plan.Omitidos.Select(o => o.Hoja).Should().Equal(hojas);
    }

    /// <summary>Un archivo hecho con la plantilla publicada, con sus rótulos escritos aquí a mano, se sigue leyendo entero.</summary>
    [Fact]
    public async Task Los_rotulos_de_la_plantilla_publicada_se_reconocen()
    {
        using var libro = LibroDePlantillaConDatos();
        foreach (var (hoja, rotulos) in new[]
        {
            ("Clientes", new[] { "Razón social", "CIF", "Crítico (C/N)" }),
            ("Empresas", ["Razón social", "Clientes asociados (separados por ;)"]),
            ("Centros", ["Nombre", "Cliente", "Empresa", "Código", "Dirección", "Contacto", "Contrato vigente hasta"]),
            ("Trabajadores", ["Nombre", "Apellidos", "DNI", "Empresa", "Fecha de nacimiento", "Email"]),
        })
            for (var i = 0; i < rotulos.Length; i++) libro.Worksheets.Worksheet(hoja).Cell(1, i + 1).Value = rotulos[i];

        var plan = await AnalizarAsync(libro, ConEmpresasExistentes());

        plan.Omitidos.Should().BeEmpty();
        new[] { "Clientes", "Empresas", "Centros", "Trabajadores" }.Select(h => FilasDe(plan, h)).Should().Equal(1, 1, 1, 1);
    }

    /// <summary>El plan lleva las Relaciones vigentes al analizar, que son las únicas que «Reemplazar» puede cerrar.</summary>
    [Fact]
    public async Task El_plan_lleva_los_Clientes_con_Relacion_vigente_al_analizar()
    {
        using var libro = LibroDePlantillaConDatos();
        var empresas = ConEmpresasExistentes();
        var (propia, cliente) = (empresas.ListaEmpresas[0], empresas.ListaEmpresas[1]);
        empresas.ListaRelacionesEmpresariales.Add(RelacionEmpresarial.Crear(propia.Id, cliente.Id, DateTime.UtcNow));

        var plan = await AnalizarAsync(libro, empresas);

        plan.Empresas.Single().ClientesConRelacion.Should().Equal(cliente.Id);
    }

    private static int FilasDe(PlanImportacionCombinadaDto plan, string hoja) => hoja switch
    {
        "Clientes" => plan.Clientes.Count,
        "Empresas" => plan.Empresas.Count,
        "Centros" => plan.Centros.Count,
        _ => plan.Trabajadores.Count
    };

    private static EmpresasQueryContextFalso ConEmpresasExistentes()
    {
        var empresas = new EmpresasQueryContextFalso();
        empresas.ListaEmpresas.AddRange([
            new Empresa("Empresa Sur S.L."),
            Empresa.CrearComoCliente("Cliente Norte S.A.", "B12345674", esCritico: false, notas: null, ejecutivoUsuarioId: null)]);
        return empresas;
    }

    private static XLWorkbook LibroDePlantillaConDatos()
    {
        var libro = NuevoLibroBase();
        EscribirClienteValido(libro, 2, "Cliente Norte S.A.");
        EscribirEmpresaValida(libro, 2, "Empresa Sur S.L.");
        libro.Worksheets.Worksheet("Empresas").Cell(2, 2).Value = "Cliente Norte S.A.";
        EscribirCentro(libro, 2, "Centro Norte");
        var trabajadores = libro.Worksheets.Worksheet("Trabajadores");
        trabajadores.Cell(2, 1).Value = "Ana";
        trabajadores.Cell(2, 2).Value = "Prueba";
        trabajadores.Cell(2, 3).Value = DniValido;
        trabajadores.Cell(2, 4).Value = "Empresa Sur S.L.";
        return libro;
    }

    [Theory]
    [InlineData("Sí")]
    [InlineData("")]
    public async Task La_columna_critico_requiere_C_o_N(string valor)
    {
        using var libro = NuevoLibroBase();
        EscribirClienteValido(libro, 2, "Empresa A");
        libro.Worksheets.Worksheet("Clientes").Cell(2, 3).Value = valor;
        EscribirClienteValido(libro, 3, "Empresa B");
        libro.Worksheets.Worksheet("Clientes").Cell(3, 2).Value = "P1234567D";
        libro.Worksheets.Worksheet("Clientes").Cell(3, 3).Value = "c";
        EscribirClienteValido(libro, 4, "Empresa C");
        libro.Worksheets.Worksheet("Clientes").Cell(4, 2).Value = "A58818501";

        var plan = await AnalizarAsync(libro);

        plan.Omitidos.Should().ContainSingle().Which.Fila.Should().Be(2);
        plan.Omitidos.Single().Motivo.Should().Contain("C").And.Contain("N");
        plan.Clientes.Select(c => (c.Fila, c.EsCritico)).Should().Equal((3, true), (4, false));
        plan.ClientesOmitidos.Should().Equal(new ClienteOmitidoDto("Empresa A", "B12345674"));
    }

    [Theory]
    [InlineData(4, "99.999", "CNAE")]
    [InlineData(5, " ", "Organización SPA")]
    public async Task Una_fila_incompleta_no_es_un_alta_ni_deja_libre_el_nombre_para_otra_Empresa(int columna, string valor, string motivo)
    {
        using var libro = NuevoLibroBase();
        EscribirClienteValido(libro, 3, "Cliente Norte S.A.");
        libro.Worksheet("Clientes").Cell(3, columna).Value = valor;

        var plan = await AnalizarAsync(libro);

        plan.Clientes.Should().BeEmpty();
        plan.ClientesOmitidos.Should().Equal(new ClienteOmitidoDto("Cliente Norte S.A.", "B12345674"));
        plan.Omitidos.Should().Contain(o => o.Hoja == "Clientes" && o.Fila == 3 && o.Motivo.Contains(motivo));
    }

    [Fact]
    public async Task El_CIF_de_la_fila_incompleta_se_puede_corregir_en_la_siguiente()
    {
        using var libro = NuevoLibroBase();
        EscribirClienteValido(libro, 2, "Cliente Norte S.A.");
        libro.Worksheet("Clientes").Cell(2, 5).Clear(XLClearOptions.Contents);
        EscribirClienteValido(libro, 3, "Cliente Norte S.A.");

        var plan = await AnalizarAsync(libro);

        plan.Omitidos.Should().ContainSingle().Which.Fila.Should().Be(2);
        var alta = plan.Clientes.Should().ContainSingle().Which;
        alta.Fila.Should().Be(3);
        alta.Cnae.Should().Be("43.21");
        alta.OrganizacionSpa.Should().Be("No tiene SPA");
    }

    private static void EscribirClienteValido(XLWorkbook libro, int fila, string razonSocial)
    {
        var hoja = libro.Worksheets.Worksheet("Clientes");
        hoja.Cell(fila, 1).Value = razonSocial;
        hoja.Cell(fila, 2).Value = "B12345674";
        hoja.Cell(fila, 3).Value = "N";
        hoja.Cell(fila, 4).Value = "43.21";
        hoja.Cell(fila, 5).Value = "No tiene SPA";
    }

    private static void EscribirEmpresaValida(XLWorkbook libro, int fila, string razonSocial)
    {
        var hoja = libro.Worksheets.Worksheet("Empresas");
        hoja.Cell(fila, 1).Value = razonSocial;
    }

    private static XLWorkbook NuevoLibroBase() => LibroCombinadoEnBlanco.Crear();

    [Fact]
    public async Task Los_Trabajadores_de_una_Empresa_de_la_Papelera_dicen_que_no_se_va_a_crear()
    {
        var libro = NuevoLibroBase();
        EscribirEmpresaValida(libro, fila: 2, razonSocial: "Empresa Sur S.L.");
        EscribirTrabajador(libro, fila: 2, DniValido);
        var identidades = await CatalogoIdentidadesEmpresa.CargarAsync(
            new SoloIdentidades(new IdentidadEmpresa(Guid.NewGuid(), null, "Empresa Sur S.L.", EstaEliminado: true)), default);

        var servicio = new ClosedXmlPlantillaCombinadaService(new CentrosQueryContextFalso(), new EmpresasQueryContextFalso(),
            new TrabajadoresQueryContextFalso(), new LimiteEmpresaPropiaSinAplicar());
        using var flujo = new MemoryStream();
        libro.SaveAs(flujo);
        flujo.Position = 0;
        var plan = await servicio.AnalizarAsync(flujo, null, default, identidades);

        plan.Omitidos.Should().ContainSingle(o => o.Hoja == "Trabajadores")
            .Which.Motivo.Should().Contain("no se va a crear");
        plan.LimiteEmpresaRechazado.Should().BeFalse();
    }

    private sealed class SoloIdentidades(params IdentidadEmpresa[] identidades) : IEmpresaRepository
    {
        public Task<IReadOnlyList<IdentidadEmpresa>> ListarIdentidadesIncluyendoBajasAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<IdentidadEmpresa>>(identidades);

        public Task<Empresa?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<Empresa>> ListarActualizadasAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> ExisteConRazonSocialAsync(string razonSocial, Guid? excluirId = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<Empresa>> ListarActivasPorRazonSocialAsync(string razonSocial, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Empresa?> ObtenerDuplicadaPorCifAsync(string cif, Guid? excluirId = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Empresa?> ObtenerDuplicadaPorRazonSocialAsync(string razonSocial, Guid? excluirId = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<Empresa>> ListarPorRazonSocialIncluyendoBajasAsync(string razonSocial, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> ExisteConCifAsync(string cif, Guid? excluirId = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> TieneTrabajadoresAsync(Guid empresaId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> TieneCentrosComoTitularAsync(Guid empresaId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> TieneTrabajadoresComoSubcontrataAsync(Guid empresaId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> TieneVehiculosAsync(Guid empresaId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void Agregar(Empresa empresa) => throw new NotSupportedException();
    }

    private static Task<PlanImportacionCombinadaDto> AnalizarAsync(XLWorkbook libro) =>
        AnalizarAsync(libro, new EmpresasQueryContextFalso());

    [Fact]
    public async Task La_vista_previa_omite_las_Empresas_que_el_limite_no_dejara_crear_y_sus_Trabajadores()
    {
        var libro = NuevoLibroBase();
        var empresas = libro.Worksheets.Worksheet("Empresas");
        empresas.Cell(2, 1).Value = "Primera S.L.";
        empresas.Cell(3, 1).Value = "Segunda S.L.";
        var trabajadores = libro.Worksheets.Worksheet("Trabajadores");
        trabajadores.Cell(2, 1).Value = "Marta";
        trabajadores.Cell(2, 2).Value = "Ruiz";
        trabajadores.Cell(2, 3).Value = DniValido;
        trabajadores.Cell(2, 4).Value = "Segunda S.L.";

        var servicio = new ClosedXmlPlantillaCombinadaService(
            new CentrosQueryContextFalso(), new EmpresasQueryContextFalso(), new TrabajadoresQueryContextFalso(),
            new LimiteDeUnaEmpresa());
        using var flujo = new MemoryStream();
        libro.SaveAs(flujo);
        flujo.Position = 0;
        var plan = await servicio.AnalizarAsync(flujo, null);

        plan.Empresas.Should().ContainSingle().Which.RazonSocial.Should().Be("Primera S.L.");
        plan.Trabajadores.Should().BeEmpty();
        plan.Omitidos.Select(o => (o.Hoja, o.Fila)).Should().Equal(("Empresas", 3), ("Trabajadores", 2));
        plan.Omitidos[0].Motivo.Should().Be(ErroresLimiteEmpresaPropia.UnaSolaEmpresaPropia.Mensaje);
    }

    private sealed class LimiteDeUnaEmpresa : ILimiteEmpresaPropia
    {
        public Task<Error?> ComprobarAltaAsync(int propiasAnadidasSinGuardar, bool esIntento, CancellationToken cancellationToken) =>
            Task.FromResult(propiasAnadidasSinGuardar >= 1 ? ErroresLimiteEmpresaPropia.UnaSolaEmpresaPropia : null);

        public Task<Error?> ComprobarGuardadoAsync(int propiasSinGuardar, CancellationToken cancellationToken) =>
            Task.FromResult<Error?>(null);

        public Task<Result> SerializarAsync(Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken) =>
            operacion(cancellationToken);
    }

    private static async Task<PlanImportacionCombinadaDto> AnalizarAsync(
        XLWorkbook libro, EmpresasQueryContextFalso empresas, CentrosQueryContextFalso? centros = null)
    {
        var servicio = new ClosedXmlPlantillaCombinadaService(
            centros ?? new CentrosQueryContextFalso(), empresas, new TrabajadoresQueryContextFalso(), new LimiteEmpresaPropiaSinAplicar());

        using var flujo = new MemoryStream();
        libro.SaveAs(flujo);
        flujo.Position = 0;
        return await servicio.AnalizarAsync(flujo, null);
    }
}
