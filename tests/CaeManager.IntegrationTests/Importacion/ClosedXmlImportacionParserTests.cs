using System.Text;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Infrastructure.Importacion;
using ClosedXML.Excel;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.IntegrationTests.Importacion;

/// <summary>
/// Contrato «nada se descarta en silencio» (Project-Hydra-Negocio/tecnico/IMPORTACION.md § 3 bis, ratificado
/// por DCR-12 decisión B, propietario 2026-08-24) sobre el paso de ANÁLISIS
/// (<see cref="ClosedXmlImportacionParser.AnalizarAsync"/>) — la misma
/// invariante que REC-045 (PR #419) cerró en el handler de escritura.
///
/// Un test por causal, no una comprobación genérica: la decisión instruye no
/// uniformizar las ramas de descarte, así que cada test exige el motivo de SU
/// rama. Los tests de "caso legítimo" prueban lo contrario y con la misma
/// importancia: que la fila de plantilla vacía, la celda de fecha vacía y el
/// centro sin marca siguen sin generar ninguna entrada — si dejaran de estarlo,
/// cualquier Excel real produciría decenas de avisos no accionables.
/// </summary>
public class ClosedXmlImportacionParserTests
{
    private const string DniValido = "12345678Z";
    private const string HojaFilial = "Trabajadores de la filial";
    private const string EmpresaMatriz = "Empresa Matriz de Prueba S.A.";
    private const string EmpresaFilial = "Empresa Filial de Prueba GmbH";
    private const string TipoDocumentoConocido = "Certificado de aptitud médica"; // Columna G (7) — ver ColumnasDocumentos.

    [Fact]
    public async Task Fila_de_Empleados_sin_nombre_ni_apellidos_pero_con_DNI_queda_omitida_con_su_motivo()
    {
        var libro = NuevoLibroBase();
        var hoja = libro.Worksheets.Worksheet("Empleados");
        hoja.Cell(4, 1).Value = 1;
        hoja.Cell(4, 4).Value = DniValido; // Solo el DNI: nombre y apellidos vacíos.

        var plan = await AnalizarAsync(libro);

        var omitido = plan.Omitidos.Should().ContainSingle(o => o.Hoja == "Empleados").Subject;
        omitido.Fila.Should().Be(4);
        omitido.Motivo.Should().Contain("Faltan datos obligatorios");
        plan.Trabajadores.Should().BeEmpty();
    }

    [Theory]
    [InlineData(5, null)] // Fecha de nacimiento.
    [InlineData(6, "ana@ejemplo.com")] // Email.
    [InlineData(7, null)] // Fecha del primer documento (Certificado de aptitud médica).
    public async Task Fila_de_Empleados_sin_nombre_ni_apellidos_ni_DNI_pero_con_otro_dato_queda_omitida(int columna, string? valorTexto)
    {
        var libro = NuevoLibroBase();
        var hoja = libro.Worksheets.Worksheet("Empleados");
        hoja.Cell(4, 1).Value = 1;
        if (valorTexto is not null) hoja.Cell(4, columna).Value = valorTexto;
        else hoja.Cell(4, columna).Value = CaeManager.Domain.Common.DiaDeNegocio.Hoy().ToDateTime(TimeOnly.MinValue).AddDays(-30);

        var plan = await AnalizarAsync(libro);

        var omitido = plan.Omitidos.Should().ContainSingle(o => o.Hoja == "Empleados").Subject;
        omitido.Fila.Should().Be(4);
        omitido.Motivo.Should().Contain("Faltan datos obligatorios");
        plan.Trabajadores.Should().BeEmpty();
    }

    [Fact]
    public async Task Fila_de_Empleados_totalmente_vacia_no_genera_ninguna_entrada()
    {
        var libro = NuevoLibroBase();
        var hoja = libro.Worksheets.Worksheet("Empleados");
        hoja.Cell(4, 1).Value = 1; // Solo el número de fila — el resto de la fila, en blanco.

        var plan = await AnalizarAsync(libro);

        plan.Omitidos.Should().BeEmpty();
        plan.Advertencias.Should().BeEmpty();
        plan.Trabajadores.Should().BeEmpty();
    }

    [Fact]
    public async Task Fecha_de_documento_ilegible_queda_omitida_nombrando_el_valor_bruto()
    {
        var libro = NuevoLibroBase();
        var hoja = libro.Worksheets.Worksheet("Empleados");
        EscribirTrabajadorValido(hoja, fila: 4);
        hoja.Cell(4, 7).Value = "No aplica"; // Columna G: texto, no una fecha.

        var plan = await AnalizarAsync(libro);

        var omitido = plan.Omitidos.Should().ContainSingle(o => o.Descripcion.Contains(TipoDocumentoConocido)).Subject;
        omitido.Hoja.Should().Be("Empleados");
        omitido.Fila.Should().Be(4);
        omitido.Motivo.Should().Contain("No aplica");
        omitido.Motivo.Should().Contain("no se pudo interpretar");
        plan.Documentos.Should().BeEmpty();
    }

    [Fact]
    public async Task Celda_de_fecha_vacia_no_genera_ninguna_entrada()
    {
        var libro = NuevoLibroBase();
        var hoja = libro.Worksheets.Worksheet("Empleados");
        EscribirTrabajadorValido(hoja, fila: 4); // Ninguna columna de documento recibe valor.

        var plan = await AnalizarAsync(libro);

        plan.Omitidos.Should().BeEmpty();
        plan.Advertencias.Should().BeEmpty();
        plan.Documentos.Should().BeEmpty();
    }

    /// <summary>REC-128, absorbido y cerrado en REC-129 con el mismo ayudante que usan los otros tres analizadores.</summary>
    [Fact]
    public async Task Fecha_de_nacimiento_ilegible_no_bloquea_al_trabajador_y_queda_como_aviso_nombrando_el_valor_bruto()
    {
        var libro = NuevoLibroBase();
        var hoja = libro.Worksheets.Worksheet("Empleados");
        EscribirTrabajadorValido(hoja, fila: 4);
        hoja.Cell(4, 5).Value = "hace treinta años"; // Columna E: texto, no una fecha.

        var plan = await AnalizarAsync(libro);

        var trabajador = plan.Trabajadores.Should().ContainSingle().Subject;
        trabajador.FechaNacimiento.Should().BeNull();

        // El trabajador sí se crea, así que no es una omisión sino un aviso (como la
        // fecha de contrato en la plantilla combinada).
        plan.Omitidos.Should().NotContain(o => o.Hoja == "Empleados");
        var aviso = plan.Advertencias.Should().ContainSingle(a => a.Hoja == "Empleados").Subject;
        aviso.Fila.Should().Be(4);
        aviso.Motivo.Should().Be("La fecha de nacimiento «hace treinta años» no se pudo interpretar; el trabajador se importó sin ese dato.");
    }

    /// <summary>Caso legítimo gemelo del anterior: celda vacía, ningún registro, y el trabajador se importa igual.</summary>
    [Fact]
    public async Task Fecha_de_nacimiento_vacia_no_genera_ninguna_entrada_y_el_trabajador_se_importa()
    {
        var libro = NuevoLibroBase();
        var hoja = libro.Worksheets.Worksheet("Empleados");
        EscribirTrabajadorValido(hoja, fila: 4); // Columna 5 (fecha de nacimiento) queda sin valor.

        var plan = await AnalizarAsync(libro);

        plan.Omitidos.Should().BeEmpty();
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
    [InlineData("12345678A", "La letra de control del DNI no es válida: debería ser Z")]
    public async Task Fila_de_Empleados_con_un_marcador_en_lugar_del_documento_queda_omitida_con_su_motivo(string documento, string motivo)
    {
        var libro = NuevoLibroBase();
        var hoja = libro.Worksheets.Worksheet("Empleados");
        EscribirTrabajadorValido(hoja, fila: 4);
        hoja.Cell(4, 4).Value = documento;

        var plan = await AnalizarAsync(libro);

        var omitido = plan.Omitidos.Should().ContainSingle(o => o.Hoja == "Empleados").Subject;
        omitido.Fila.Should().Be(4);
        omitido.Descripcion.Should().Contain(documento);
        omitido.Motivo.Should().Contain(motivo);
        plan.Trabajadores.Should().BeEmpty();
    }

    /// <summary>Sin forma de DNI ni de NIE, el documento se importa como Pasaporte y la fila lo avisa.</summary>
    [Fact]
    public async Task Documento_sin_forma_de_DNI_ni_NIE_se_importa_como_Pasaporte_con_aviso()
    {
        var libro = NuevoLibroBase();
        var hoja = libro.Worksheets.Worksheet("Empleados");
        EscribirTrabajadorValido(hoja, fila: 4);
        hoja.Cell(4, 4).Value = "ab-123.4567";

        var plan = await AnalizarAsync(libro);

        plan.Omitidos.Should().BeEmpty();
        plan.Trabajadores.Should().ContainSingle().Which.Dni.Should().Be("AB1234567");
        var aviso = plan.Advertencias.Should().ContainSingle(a => a.Hoja == "Empleados").Subject;
        aviso.Fila.Should().Be(4);
        aviso.Motivo.Should().Contain(CaeManager.Domain.Trabajadores.CriterioDocumentoIdentidadTrabajador.AvisoPasaporte);
    }

    [Fact]
    public async Task Tipo_de_documento_fuera_del_catalogo_queda_omitido_y_no_en_Advertencias()
    {
        var libro = NuevoLibroBase();
        var hoja = libro.Worksheets.Worksheet("Empleados");
        EscribirTrabajadorValido(hoja, fila: 4);
        hoja.Cell(4, 7).Value = CaeManager.Domain.Common.DiaDeNegocio.Hoy().ToDateTime(TimeOnly.MinValue).AddDays(-30); // Fecha válida, pero el tipo no está en el catálogo (fake sin sembrar).

        var plan = await AnalizarAsync(libro);

        var omitido = plan.Omitidos.Should().ContainSingle(o => o.Descripcion.Contains(TipoDocumentoConocido)).Subject;
        omitido.Motivo.Should().Contain("No existe este tipo de documento en el catálogo");
        plan.Advertencias.Should().NotContain(a => a.Descripcion.Contains(TipoDocumentoConocido));
        plan.Advertencias.Should().NotContain(a => a.Motivo.Contains("se omitió"));
        plan.Documentos.Should().BeEmpty();
    }

    [Theory]
    [InlineData(AmbitoAplicacion.Trabajador, true)]
    [InlineData(AmbitoAplicacion.Empresa, false)]
    public async Task La_plantilla_CAE_completa_solo_propone_documentos_de_tipos_activos_de_trabajador(
        AmbitoAplicacion ambito, bool archivar)
    {
        using var libro = NuevoLibroBase();
        var hoja = libro.Worksheets.Worksheet("Empleados");
        EscribirTrabajadorValido(hoja, fila: 4);
        hoja.Cell(4, 7).Value = new DateTime(2025, 1, 1);
        var tipos = new TiposDocumentoQueryContextFalso();
        var tipo = new TipoDocumento(TipoDocumentoConocido, null, false, 1, ambito);
        if (archivar) tipo.Archivar(null);
        tipos.ListaTiposDocumento.Add(tipo);

        var plan = await AnalizarAsync(libro, new EmpresasQueryContextFalso(), tipos);

        plan.Documentos.Should().BeEmpty();
        plan.Omitidos.Should().ContainSingle(o => o.Hoja == "Empleados" && o.Fila == 4 && o.Descripcion.Contains(TipoDocumentoConocido));
        plan.Trabajadores.Should().ContainSingle();
    }

    /// <summary>
    /// El documento lleva la hoja de trabajadores de la que salió (la de
    /// empleados o la de extranjeros, posiciones 2 y 3 de
    /// <see cref="NuevoLibroBase"/>), para que un omitido al escribir se
    /// reporte en su hoja real.
    /// </summary>
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Documento_lleva_la_hoja_de_trabajadores_de_la_que_salio(int posicionHoja)
    {
        var libro = NuevoLibroBase();
        var hoja = libro.Worksheet(posicionHoja);
        EscribirTrabajadorValido(hoja, fila: 4);
        hoja.Cell(4, 7).Value = CaeManager.Domain.Common.DiaDeNegocio.Hoy().ToDateTime(TimeOnly.MinValue).AddDays(-30);
        var tipos = new TiposDocumentoQueryContextFalso();
        tipos.ListaTiposDocumento.Add(new CaeManager.Domain.Documentos.TipoDocumento(
            TipoDocumentoConocido, vigenciaMeses: null, aplicaVencimientoAutomatico: false, orden: 1,
            ambitoAplicacion: CaeManager.Domain.Documentos.AmbitoAplicacion.Trabajador));

        var plan = await AnalizarAsync(libro, new EmpresasQueryContextFalso(), tipos);

        var documento = plan.Documentos.Should().ContainSingle().Subject;
        documento.NombreTipoDocumento.Should().Be(TipoDocumentoConocido);
        documento.Hoja.Should().Be(hoja.Name);
    }

    [Fact]
    public async Task Fila_de_Asignaciones_sin_nombre_ni_apellidos_pero_con_marca_de_centro_queda_omitida()
    {
        var libro = NuevoLibroBase();
        ConfigurarUnCentro(libro, "Centro Norte");
        var hojaAsignaciones = libro.Worksheets.Worksheet("Asignaciones");
        hojaAsignaciones.Cell(5, 1).Value = 1;
        hojaAsignaciones.Cell(5, 4).Value = "X"; // Marca la única columna de centro, sin nombre ni apellidos.

        var plan = await AnalizarAsync(libro);

        var omitido = plan.Omitidos.Should().ContainSingle(o => o.Hoja == "Asignaciones").Subject;
        omitido.Fila.Should().Be(5);
        omitido.Motivo.Should().Contain("Faltan nombre o apellidos");
        plan.Advertencias.Should().BeEmpty();
        plan.Asignaciones.Should().BeEmpty();
    }

    [Fact]
    public async Task Fila_de_Asignaciones_totalmente_vacia_no_genera_ninguna_entrada()
    {
        var libro = NuevoLibroBase();
        ConfigurarUnCentro(libro, "Centro Norte");
        var hojaAsignaciones = libro.Worksheets.Worksheet("Asignaciones");
        hojaAsignaciones.Cell(5, 1).Value = 1; // Solo el número de fila — sin nombre, apellidos ni marcas.

        var plan = await AnalizarAsync(libro);

        plan.Omitidos.Should().NotContain(o => o.Hoja == "Asignaciones" && o.Fila == 5);
        plan.Advertencias.Should().BeEmpty();
        plan.Asignaciones.Should().BeEmpty();
    }

    [Fact]
    public async Task Columna_de_centro_sin_marca_no_genera_ninguna_entrada()
    {
        var libro = NuevoLibroBase();
        ConfigurarUnCentro(libro, "Centro Norte");
        var hojaEmpleados = libro.Worksheets.Worksheet("Empleados");
        EscribirTrabajadorValido(hojaEmpleados, fila: 4, nombre: "Ana", apellidos: "García");

        var hojaAsignaciones = libro.Worksheets.Worksheet("Asignaciones");
        hojaAsignaciones.Cell(5, 1).Value = 1;
        hojaAsignaciones.Cell(5, 2).Value = "Ana";
        hojaAsignaciones.Cell(5, 3).Value = "García";
        // Columna 4 (única columna de centro) queda sin marcar a propósito.

        var plan = await AnalizarAsync(libro);

        plan.Omitidos.Should().NotContain(o => o.Hoja == "Asignaciones");
        plan.Asignaciones.Should().BeEmpty();
    }

    /// <summary>
    /// Mismo defecto que <c>ClosedXmlPlantillaClientesServiceTests.Empresa_homonima_...</c>:
    /// Centros_Plataformas también compara por nombre contra CUALQUIER Empresa,
    /// no contra Cliente empresarial (<c>EsCritico != null</c>) como hace
    /// EjecutarImportacionCommandHandler — una Subcontrata homónima no puede
    /// marcar la fila como "cliente ya existente".
    /// </summary>
    [Fact]
    public async Task Centro_cuyo_nombre_coincide_con_una_Empresa_que_no_es_Cliente_no_se_marca_como_cliente_existente()
    {
        var libro = NuevoLibroBase();
        var hojaCentros = libro.Worksheets.Worksheet("Centros_Plataformas");
        hojaCentros.Cell(5, 2).Value = "Subcontrata Homónima S.L.";

        var empresas = new EmpresasQueryContextFalso();
        empresas.ListaEmpresas.Add(new Empresa("Subcontrata Homónima S.L.")); // EsCritico == null: no es Cliente.

        var plan = await AnalizarAsync(libro, empresas);

        var clienteCentro = plan.ClientesCentros.Should().ContainSingle().Subject;
        clienteCentro.YaExisteCliente.Should().BeFalse();
    }

    /// <summary>
    /// La Empresa de cada hoja de Trabajadores sale de la configuración, no del código: cada Trabajador
    /// y cada alta de Empresa llevan la razón social y la fila real de la hoja de la que salen.
    /// </summary>
    [Fact]
    public async Task La_Empresa_de_cada_hoja_de_Trabajadores_sale_de_la_configuracion_y_la_fila_viaja_en_el_plan()
    {
        var libro = NuevoLibroBase();
        var hojaEmpleados = libro.Worksheets.Worksheet("Empleados");
        EscribirTrabajadorValido(hojaEmpleados, fila: 4);
        EscribirTrabajadorValido(hojaEmpleados, fila: 5, nombre: "Luis", apellidos: "Mora");
        hojaEmpleados.Cell(5, 4).Value = "99999999R";
        EscribirTrabajadorValido(libro.Worksheets.Worksheet(HojaFilial), fila: 4, nombre: "Pedro", apellidos: "Soler");
        libro.Worksheets.Worksheet(HojaFilial).Cell(4, 4).Value = "11111111H";

        var plan = await AnalizarAsync(libro);

        plan.Empresas.Select(e => (e.RazonSocial, e.Hoja, e.Fila)).Should().BeEquivalentTo(
            new[] { (EmpresaMatriz, "Empleados", 4), (EmpresaFilial, HojaFilial, 4) });
        plan.Trabajadores.Select(t => (t.RazonSocialEmpresa, t.Hoja, t.Fila)).Should().BeEquivalentTo(
            new[] { (EmpresaMatriz, "Empleados", 4), (EmpresaMatriz, "Empleados", 5), (EmpresaFilial, HojaFilial, 4) });
    }

    [Fact]
    public async Task Los_documentos_y_las_asignaciones_del_plan_llevan_la_fila_real_de_su_hoja()
    {
        var libro = NuevoLibroBase();
        ConfigurarUnCentro(libro, "Centro Norte");
        var hojaEmpleados = libro.Worksheets.Worksheet("Empleados");
        EscribirTrabajadorValido(hojaEmpleados, fila: 4, nombre: "Ana", apellidos: "García");
        hojaEmpleados.Cell(4, 7).Value = CaeManager.Domain.Common.DiaDeNegocio.Hoy().ToDateTime(TimeOnly.MinValue).AddDays(-30);
        var hojaAsignaciones = libro.Worksheets.Worksheet("Asignaciones");
        hojaAsignaciones.Cell(5, 1).Value = 1;
        hojaAsignaciones.Cell(5, 2).Value = "Ana";
        hojaAsignaciones.Cell(5, 3).Value = "García";
        hojaAsignaciones.Cell(5, 4).Value = "X";
        var tipos = new TiposDocumentoQueryContextFalso();
        tipos.ListaTiposDocumento.Add(new CaeManager.Domain.Documentos.TipoDocumento(
            TipoDocumentoConocido, vigenciaMeses: null, aplicaVencimientoAutomatico: false, orden: 1,
            ambitoAplicacion: CaeManager.Domain.Documentos.AmbitoAplicacion.Trabajador));

        var plan = await AnalizarAsync(libro, new EmpresasQueryContextFalso(), tipos);

        plan.Documentos.Should().ContainSingle().Which.Should().Match<CaeManager.Application.Importacion.DocumentoImportadoDto>(
            d => d.Hoja == "Empleados" && d.Fila == 4);
        plan.Asignaciones.Should().ContainSingle().Which.Should().Match<CaeManager.Application.Importacion.AsignacionImportadaDto>(
            a => a.Hoja == "Asignaciones" && a.Fila == 5);
        plan.ClientesCentros.Should().ContainSingle().Which.Fila.Should().Be(5);
    }

    /// <summary>Sin Empresa declarada el lector no inventa una: lo dice y no lee Trabajadores.</summary>
    [Fact]
    public async Task Sin_hojas_de_Trabajadores_configuradas_no_se_lee_ningun_Trabajador_y_se_dice_en_Omitidos()
    {
        var libro = NuevoLibroBase();
        EscribirTrabajadorValido(libro.Worksheets.Worksheet("Empleados"), fila: 4);

        var plan = await AnalizarAsync(libro, new EmpresasQueryContextFalso(), opciones: new OpcionesPlantillaCaeCompleta());

        plan.Trabajadores.Should().BeEmpty();
        plan.Empresas.Should().BeEmpty();
        var omitido = plan.Omitidos.Should().ContainSingle(o => o.Hoja == "Configuración").Subject;
        omitido.Motivo.Should().Contain("no tiene configuradas").And.Contain("Trabajadores");
    }

    [Fact]
    public async Task Una_entrada_de_configuracion_sin_razon_social_no_se_lee()
    {
        var libro = NuevoLibroBase();
        EscribirTrabajadorValido(libro.Worksheets.Worksheet("Empleados"), fila: 4);
        var opciones = new OpcionesPlantillaCaeCompleta { HojasTrabajadores = [new() { Hoja = "Empleados", RazonSocialEmpresa = "  " }] };

        var plan = await AnalizarAsync(libro, new EmpresasQueryContextFalso(), opciones: opciones);

        plan.Trabajadores.Should().BeEmpty();
        plan.Omitidos.Should().ContainSingle(o => o.Hoja == "Configuración");
    }

    [Fact]
    public async Task Dos_hojas_de_la_misma_Empresa_dan_una_sola_alta_de_Empresa()
    {
        var libro = NuevoLibroBase();
        EscribirTrabajadorValido(libro.Worksheets.Worksheet("Empleados"), fila: 4);
        var hojaFilial = libro.Worksheets.Worksheet(HojaFilial);
        EscribirTrabajadorValido(hojaFilial, fila: 4, nombre: "Pedro", apellidos: "Soler");
        hojaFilial.Cell(4, 4).Value = "99999999R";
        var opciones = new OpcionesPlantillaCaeCompleta
        {
            HojasTrabajadores = [new() { Hoja = "Empleados", RazonSocialEmpresa = EmpresaMatriz }, new() { Hoja = HojaFilial, RazonSocialEmpresa = EmpresaMatriz.ToUpperInvariant() }],
        };

        var plan = await AnalizarAsync(libro, new EmpresasQueryContextFalso(), opciones: opciones);

        plan.Empresas.Should().ContainSingle();
        plan.Trabajadores.Should().HaveCount(2);
    }

    /// <summary>Una fila en blanco no termina la hoja de Trabajadores; una fila con datos y sin número es un pie o una fila incompleta, y se dice.</summary>
    [Fact]
    public async Task La_hoja_de_Trabajadores_se_lee_mas_alla_de_una_fila_en_blanco_y_las_filas_sin_numero_quedan_omitidas()
    {
        var libro = NuevoLibroBase();
        var hoja = libro.Worksheets.Worksheet("Empleados");
        EscribirTrabajadorValido(hoja, fila: 4);
        hoja.Cell(5, 2).Value = "   ";
        EscribirTrabajadorValido(hoja, fila: 6, nombre: "Luis", apellidos: "Mora");
        hoja.Cell(6, 4).Value = "99999999R";
        EscribirTrabajadorValido(hoja, fila: 7, nombre: "Pedro", apellidos: "Soler");
        hoja.Cell(7, 1).Value = Blank.Value;
        hoja.Cell(9, 1).Value = "TOTAL TRABAJADORES";

        var plan = await AnalizarAsync(libro);

        plan.Trabajadores.Select(t => t.Fila).Should().Equal(4, 6);
        plan.Omitidos.Select(o => (o.Hoja, o.Fila)).Should().Equal(("Empleados", 7), ("Empleados", 9));
        plan.Omitidos.Should().OnlyContain(o => o.Motivo.Contains("no tiene número"));
        plan.Omitidos[0].Descripcion.Should().Contain("Pedro");
    }

    [Fact]
    public async Task La_hoja_Asignaciones_se_lee_mas_alla_de_una_fila_en_blanco_y_las_filas_sin_numero_quedan_omitidas()
    {
        var libro = NuevoLibroBase();
        ConfigurarUnCentro(libro, "Centro Norte");
        var hojaEmpleados = libro.Worksheets.Worksheet("Empleados");
        EscribirTrabajadorValido(hojaEmpleados, fila: 4);
        EscribirTrabajadorValido(hojaEmpleados, fila: 5, nombre: "Luis", apellidos: "Mora");
        hojaEmpleados.Cell(5, 4).Value = "99999999R";
        var hoja = libro.Worksheets.Worksheet("Asignaciones");
        EscribirAsignacion(hoja, fila: 5, "Marta", "Ruiz", columna: 4);
        EscribirAsignacion(hoja, fila: 7, "Luis", "Mora", columna: 4);
        hoja.Cell(9, 1).Value = "TOTAL POR CENTRO";
        hoja.Cell(9, 4).Value = 2;
        hoja.Cell(10, 5).Value = 0; // Columna TOTAL CENTROS de una fila en blanco: no es un dato que se lea.

        var plan = await AnalizarAsync(libro);

        plan.Asignaciones.Select(a => (a.Dni, a.Fila)).Should().Equal((DniValido, 5), ("99999999R", 7));
        var omitido = plan.Omitidos.Should().ContainSingle().Subject;
        (omitido.Hoja, omitido.Fila, omitido.Descripcion).Should().Be(("Asignaciones", 9, "TOTAL POR CENTRO"));
        omitido.Motivo.Should().Contain("no tiene número");
    }

    /// <summary>
    /// Un Centro debajo de una fila en blanco no se distingue de una nota: se omite diciendo cómo corregirlo y, como falta en
    /// la tabla, no se empareja ninguna Asignación por posición.
    /// </summary>
    [Fact]
    public async Task Un_Centro_debajo_de_una_fila_en_blanco_se_omite_con_su_motivo_y_no_se_empareja_ninguna_Asignacion()
    {
        var libro = NuevoLibroBase();
        ConfigurarCentros(libro, columnas: 2, (5, "Centro Norte"), (7, "Centro Sur"));
        EscribirTrabajadorValido(libro.Worksheets.Worksheet("Empleados"), fila: 4);
        EscribirAsignacion(libro.Worksheets.Worksheet("Asignaciones"), fila: 5, "Marta", "Ruiz", columna: 4);

        var plan = await AnalizarAsync(libro);

        plan.ClientesCentros.Should().ContainSingle().Which.Nombre.Should().Be("Centro Norte");
        plan.Asignaciones.Should().BeEmpty();
        plan.Omitidos.Should().Contain(o => o.Hoja == "Centros_Plataformas" && o.Fila == 7 && o.Motivo.Contains("quita la fila en blanco"));
        plan.Omitidos.Should().Contain(o => o.Hoja == "Asignaciones" && o.Motivo.Contains("no se puede emparejar por posición"));
    }

    /// <summary>
    /// Con la tabla ya completa (tantos Centros como columnas en Asignaciones), lo que haya debajo es un pie: se dice y no
    /// se toma por un Centro, porque descuadraría el emparejamiento por posición de todas las Asignaciones.
    /// </summary>
    [Fact]
    public async Task Las_notas_debajo_de_la_tabla_de_Centros_quedan_omitidas_y_no_descuadran_las_Asignaciones()
    {
        var libro = NuevoLibroBase();
        ConfigurarUnCentro(libro, "Centro Norte");
        var hojaCentros = libro.Worksheets.Worksheet("Centros_Plataformas");
        hojaCentros.Cell(7, 2).Value = "Nota: revisar las claves cada trimestre";
        hojaCentros.Cell(8, 1).Value = "TOTAL CENTROS: 1";
        EscribirTrabajadorValido(libro.Worksheets.Worksheet("Empleados"), fila: 4);
        EscribirAsignacion(libro.Worksheets.Worksheet("Asignaciones"), fila: 5, "Marta", "Ruiz", columna: 4);

        var plan = await AnalizarAsync(libro);

        plan.ClientesCentros.Should().ContainSingle().Which.Nombre.Should().Be("Centro Norte");
        plan.Asignaciones.Should().ContainSingle().Which.NombreCentro.Should().Be("Centro Norte");
        plan.Omitidos.Select(o => (o.Hoja, o.Fila)).Should().Equal(("Centros_Plataformas", 7), ("Centros_Plataformas", 8));
    }

    /// <summary>Sin el nombre de un Centro no se sabe de quién es su columna: la fila se omite y no se empareja ninguna Asignación.</summary>
    [Fact]
    public async Task Una_fila_de_Centro_sin_nombre_queda_omitida_y_no_corre_las_columnas_de_Asignaciones()
    {
        var libro = NuevoLibroBase();
        ConfigurarCentros(libro, columnas: 3, (5, "Centro Norte"), (7, "Centro Sur"));
        libro.Worksheets.Worksheet("Centros_Plataformas").Cell(6, 9).Value = "Calle Mayor, 1";
        EscribirTrabajadorValido(libro.Worksheets.Worksheet("Empleados"), fila: 4);
        EscribirAsignacion(libro.Worksheets.Worksheet("Asignaciones"), fila: 5, "Marta", "Ruiz", columna: 5);

        var plan = await AnalizarAsync(libro);

        plan.ClientesCentros.Select(c => c.Nombre).Should().Equal("Centro Norte");
        plan.Asignaciones.Should().BeEmpty("no se puede saber a qué Centro corresponde cada columna");
        plan.Omitidos.Should().Contain(o => o.Hoja == "Centros_Plataformas" && o.Fila == 6 && o.Motivo.Contains("Falta el nombre"));
        plan.Omitidos.Should().Contain(o => o.Hoja == "Asignaciones" && o.Motivo.Contains("no se puede emparejar por posición"));
    }

    /// <summary>
    /// Falta la fila de un Centro que sí tiene columna: lo que haya debajo de la tabla no ocupa su lugar, aunque así cuadre el
    /// número y traiga otros datos, y no se empareja ninguna Asignación.
    /// </summary>
    [Theory]
    [InlineData(null, null)]
    [InlineData("TOTAL", "3")]
    public async Task Una_nota_no_ocupa_el_lugar_de_un_Centro_que_falta(string? columnaA, string? columnaG)
    {
        var libro = NuevoLibroBase();
        ConfigurarCentros(libro, columnas: 3, (5, "Centro Norte"), (6, "Centro Sur"), (8, "Revisar las claves cada trimestre"));
        var hojaCentros = libro.Worksheets.Worksheet("Centros_Plataformas");
        if (columnaA is not null) hojaCentros.Cell(8, 1).Value = columnaA;
        if (columnaG is not null) hojaCentros.Cell(8, 7).Value = columnaG;
        EscribirTrabajadorValido(libro.Worksheets.Worksheet("Empleados"), fila: 4);
        EscribirAsignacion(libro.Worksheets.Worksheet("Asignaciones"), fila: 5, "Marta", "Ruiz", columna: 5);

        var plan = await AnalizarAsync(libro);

        plan.ClientesCentros.Select(c => c.Nombre).Should().Equal("Centro Norte", "Centro Sur");
        plan.Asignaciones.Should().BeEmpty("no se puede saber a qué Centro corresponde cada columna");
        plan.Omitidos.Should().Contain(o => o.Hoja == "Centros_Plataformas" && o.Fila == 8);
    }

    /// <summary>
    /// Una fila de Trabajadores omitida sigue siendo una persona del archivo: su nombre no identifica solo a la otra que lo
    /// lleva. El orden de las filas no cambia el resultado.
    /// </summary>
    [Theory]
    [InlineData("99999999A", true, 4, 5)]
    [InlineData("99999999A", true, 5, 4)]
    [InlineData("PENDIENTE", true, 4, 5)]
    [InlineData(null, true, 4, 5)]
    [InlineData("99999999R", false, 4, 5)]
    public async Task Un_nombre_que_tambien_lleva_una_fila_omitida_no_recibe_Asignaciones(string? dniOmitida, bool conNumero, int filaValida, int filaOmitida)
    {
        var libro = NuevoLibroBase();
        ConfigurarUnCentro(libro, "Centro Norte");
        var hoja = libro.Worksheets.Worksheet("Empleados");
        EscribirTrabajadorValido(hoja, filaValida);
        EscribirTrabajadorValido(hoja, filaOmitida);
        hoja.Cell(filaOmitida, 4).Value = dniOmitida is null ? Blank.Value : dniOmitida;
        if (!conNumero) hoja.Cell(filaOmitida, 1).Value = Blank.Value;
        EscribirAsignacion(libro.Worksheets.Worksheet("Asignaciones"), fila: 5, "Marta", "Ruiz", columna: 4);

        var plan = await AnalizarAsync(libro);

        plan.Trabajadores.Should().ContainSingle().Which.Fila.Should().Be(filaValida);
        plan.Asignaciones.Should().BeEmpty();
        plan.Omitidos.Should().Contain(o => o.Hoja == "Asignaciones" && o.Fila == 5 && o.Motivo.Contains("varios Trabajadores con este nombre"));
    }

    /// <summary>También cuenta la fila omitida que trae el nombre entero en una sola celda.</summary>
    [Fact]
    public async Task Un_nombre_escrito_entero_en_una_celda_de_una_fila_omitida_tambien_cuenta()
    {
        var libro = NuevoLibroBase();
        ConfigurarUnCentro(libro, "Centro Norte");
        var hoja = libro.Worksheets.Worksheet("Empleados");
        EscribirTrabajadorValido(hoja, fila: 4);
        hoja.Cell(5, 1).Value = 2;
        hoja.Cell(5, 2).Value = "Marta Ruiz";
        hoja.Cell(5, 4).Value = "99999999R";
        EscribirAsignacion(libro.Worksheets.Worksheet("Asignaciones"), fila: 5, "Marta", "Ruiz", columna: 4);

        var plan = await AnalizarAsync(libro);

        plan.Asignaciones.Should().BeEmpty();
        plan.Omitidos.Select(o => (o.Hoja, o.Fila)).Should().Equal(("Empleados", 5), ("Asignaciones", 5));
    }

    /// <summary>La fila omitida por repetir el DNI de otra persona no le pasa a esta sus Asignaciones.</summary>
    [Fact]
    public async Task Un_nombre_que_solo_lleva_una_fila_omitida_no_se_resuelve_al_Trabajador_que_tiene_su_DNI()
    {
        var libro = NuevoLibroBase();
        ConfigurarUnCentro(libro, "Centro Norte");
        var hoja = libro.Worksheets.Worksheet("Empleados");
        EscribirTrabajadorValido(hoja, fila: 4);
        EscribirTrabajadorValido(hoja, fila: 5, nombre: "Luis", apellidos: "Mora");
        EscribirAsignacion(libro.Worksheets.Worksheet("Asignaciones"), fila: 5, "Luis", "Mora", columna: 4);

        var plan = await AnalizarAsync(libro);

        plan.Asignaciones.Should().BeEmpty();
        plan.Omitidos.Should().Contain(o => o.Hoja == "Asignaciones" && o.Fila == 5 && o.Motivo.Contains("No se encontró este trabajador"));
    }

    /// <summary>
    /// Asignaciones identifica al Trabajador solo por el nombre: con dos DNI bajo el mismo nombre (también en hojas
    /// distintas) ninguna fila se resuelve, en vez de ir todas a uno de los dos.
    /// </summary>
    [Theory]
    [InlineData("Empleados")]
    [InlineData(HojaFilial)]
    public async Task Dos_Trabajadores_con_el_mismo_nombre_y_distinto_DNI_omiten_sus_filas_de_Asignaciones(string hojaDelSegundo)
    {
        var libro = NuevoLibroBase();
        ConfigurarCentros(libro, columnas: 2, (5, "Centro Norte"), (6, "Centro Sur"));
        EscribirTrabajadorValido(libro.Worksheets.Worksheet("Empleados"), fila: 4);
        var segunda = libro.Worksheets.Worksheet(hojaDelSegundo);
        EscribirTrabajadorValido(segunda, fila: 5, nombre: "MARTA", apellidos: "Ruiz");
        segunda.Cell(5, 4).Value = "99999999R";
        var hojaAsignaciones = libro.Worksheets.Worksheet("Asignaciones");
        EscribirAsignacion(hojaAsignaciones, fila: 5, "Marta", "Ruiz", columna: 4);
        EscribirAsignacion(hojaAsignaciones, fila: 6, "Marta", "Ruiz", columna: 5);

        var plan = await AnalizarAsync(libro);

        plan.Trabajadores.Should().HaveCount(2, "los dos Trabajadores se importan: solo sus Asignaciones son ambiguas");
        plan.Asignaciones.Should().BeEmpty();
        plan.Omitidos.Select(o => (o.Hoja, o.Fila)).Should().Equal(("Asignaciones", 5), ("Asignaciones", 6));
        plan.Omitidos.Should().OnlyContain(o => o.Motivo.Contains("varios Trabajadores con este nombre"));
    }

    [Theory]
    [InlineData(DniValido)]
    [InlineData("12345678-z")]
    public async Task El_mismo_DNI_repetido_con_el_mismo_nombre_no_es_ambiguo_para_Asignaciones(string dniRepetido)
    {
        var libro = NuevoLibroBase();
        ConfigurarUnCentro(libro, "Centro Norte");
        EscribirTrabajadorValido(libro.Worksheets.Worksheet("Empleados"), fila: 4);
        EscribirTrabajadorValido(libro.Worksheets.Worksheet(HojaFilial), fila: 4);
        libro.Worksheets.Worksheet(HojaFilial).Cell(4, 4).Value = dniRepetido;
        EscribirAsignacion(libro.Worksheets.Worksheet("Asignaciones"), fila: 5, "Marta", "Ruiz", columna: 4);

        var plan = await AnalizarAsync(libro);

        plan.Asignaciones.Should().ContainSingle().Which.Dni.Should().Be(DniValido);
        plan.Omitidos.Should().ContainSingle().Which.Motivo.Should().Contain("DNI duplicado");
    }

    private static void EscribirAsignacion(IXLWorksheet hoja, int fila, string nombre, string apellidos, int columna)
    {
        hoja.Cell(fila, 1).Value = fila - 4;
        hoja.Cell(fila, 2).Value = nombre;
        hoja.Cell(fila, 3).Value = apellidos;
        hoja.Cell(fila, columna).Value = "X";
    }

    /// <summary>Los Centros en sus filas de Centros_Plataformas y las columnas de centro que tiene la cabecera de Asignaciones.</summary>
    private static void ConfigurarCentros(XLWorkbook libro, int columnas, params (int Fila, string Nombre)[] centros)
    {
        foreach (var (fila, nombre) in centros)
            libro.Worksheets.Worksheet("Centros_Plataformas").Cell(fila, 2).Value = nombre;
        var hojaAsignaciones = libro.Worksheets.Worksheet("Asignaciones");
        for (var i = 0; i < columnas; i++)
            hojaAsignaciones.Cell(4, 4 + i).Value = $"Columna {i + 1}";
        hojaAsignaciones.Cell(4, 4 + columnas).Value = "TOTAL CENTROS";
    }

    /// <summary>
    /// Las cuatro hojas que <see cref="ClosedXmlImportacionParser.AnalizarAsync"/>
    /// espera siempre, vacías: sin esto, la ausencia de cualquiera de ellas
    /// registraría su propio "Hoja completa no encontrada" en Omitidos y
    /// contaminaría el test de la causal que de verdad se quiere aislar.
    /// </summary>
    private static XLWorkbook NuevoLibroBase()
    {
        var libro = new XLWorkbook();
        libro.Worksheets.Add("Centros_Plataformas");
        libro.Worksheets.Add("Empleados");
        libro.Worksheets.Add(HojaFilial);
        libro.Worksheets.Add("Asignaciones");
        return libro;
    }

    private static void EscribirTrabajadorValido(IXLWorksheet hoja, int fila, string nombre = "Marta", string apellidos = "Ruiz")
    {
        hoja.Cell(fila, 1).Value = fila - 3;
        hoja.Cell(fila, 2).Value = nombre;
        hoja.Cell(fila, 3).Value = apellidos;
        hoja.Cell(fila, 4).Value = DniValido;
    }

    /// <summary>
    /// Da de alta un único Centro en Centros_Plataformas y su columna
    /// correspondiente (por posición) en la cabecera de Asignaciones — el
    /// mínimo que exige <c>AnalizarAsignaciones</c> para no descartar la hoja
    /// entera por descuadre de columnas.
    /// </summary>
    private static void ConfigurarUnCentro(XLWorkbook libro, string nombreCentro)
    {
        var hojaCentros = libro.Worksheets.Worksheet("Centros_Plataformas");
        hojaCentros.Cell(5, 2).Value = nombreCentro;

        var hojaAsignaciones = libro.Worksheets.Worksheet("Asignaciones");
        hojaAsignaciones.Cell(4, 4).Value = "Centro 1";
        hojaAsignaciones.Cell(4, 5).Value = "TOTAL CENTROS";
    }

    /// <summary>Las dos hojas de Trabajadores del libro base, cada una con la razón social que declara la configuración.</summary>
    private static OpcionesPlantillaCaeCompleta OpcionesDePrueba() => new()
    {
        HojasTrabajadores =
        [
            new() { Hoja = "Empleados", RazonSocialEmpresa = EmpresaMatriz },
            new() { Hoja = HojaFilial, RazonSocialEmpresa = EmpresaFilial },
        ],
    };

    private static Task<CaeManager.Application.Importacion.PlanImportacionDto> AnalizarAsync(XLWorkbook libro) =>
        AnalizarAsync(libro, new EmpresasQueryContextFalso());

    private static async Task<CaeManager.Application.Importacion.PlanImportacionDto> AnalizarAsync(
        XLWorkbook libro, EmpresasQueryContextFalso empresas, TiposDocumentoQueryContextFalso? tipos = null,
        OpcionesPlantillaCaeCompleta? opciones = null)
    {
        var parser = new ClosedXmlImportacionParser(
            new AsignacionesQueryContextFalso(), new CentrosQueryContextFalso(), new DocumentosQueryContextFalso(),
            empresas, tipos ?? new TiposDocumentoQueryContextFalso(), new TrabajadoresQueryContextFalso(),
            Options.Create(opciones ?? OpcionesDePrueba()));

        using var flujo = new MemoryStream();
        libro.SaveAs(flujo);
        flujo.Position = 0;
        return await parser.AnalizarAsync(flujo);
    }

    // ─── Cadena real de la plantilla de Importación: analizador → ámbito de una carga masiva acotada ───────────────

    private static async Task<CaeManager.Application.Importacion.PlanImportacionDto> AnalizadoAcotadoAsync(bool existente, bool visible)
    {
        var empresas = new EmpresasQueryContextFalso();
        var trabajadores = new TrabajadoresQueryContextFalso();
        var empresa = new Empresa(EmpresaMatriz);
        var trabajador = CaeManager.Domain.Trabajadores.Trabajador.DeEmpresa(empresa.Id, "Marta", "Ruiz", DniValido);
        if (existente)
        {
            empresas.ListaEmpresas.Add(empresa);
            trabajadores.ListaTrabajadores.Add(trabajador);
        }

        var libro = NuevoLibroBase();
        EscribirTrabajadorValido(libro.Worksheets.Worksheet("Empleados"), fila: 4);

        var parser = new ClosedXmlImportacionParser(
            new AsignacionesQueryContextFalso(), new CentrosQueryContextFalso(), new DocumentosQueryContextFalso(),
            empresas, new TiposDocumentoQueryContextFalso(), trabajadores, Options.Create(OpcionesDePrueba()));
        var alcance = visible
            ? new AlcanceDatosServiceFalso(trabajadorIds: [trabajador.Id], empresaIdsParaGestion: [empresa.Id])
            : new AlcanceDatosServiceFalso(trabajadorIds: [], empresaIdsParaGestion: [], clienteIds: [], centroIdsParaGestion: []);
        var recorte = new CaeManager.Application.Importacion.RecorteDeAnalisisAlAmbito(
            new AutoridadAcotadaFalsa(), alcance, empresas, new CentrosQueryContextFalso(), trabajadores, new AsignacionesQueryContextFalso());

        using var flujo = new MemoryStream();
        libro.SaveAs(flujo);
        flujo.Position = 0;
        return await recorte.RecortarAsync(await parser.AnalizarAsync(flujo), default);
    }

    [Fact]
    public async Task Con_autoridad_acotada_un_Trabajador_y_una_Empresa_fuera_de_ambito_dan_el_mismo_plan_que_si_no_existieran()
    {
        var fuera = await AnalizadoAcotadoAsync(existente: true, visible: false);
        var inexistente = await AnalizadoAcotadoAsync(existente: false, visible: false);

        fuera.Should().BeEquivalentTo(inexistente, o => o.Excluding(p => p.OperacionId).WithStrictOrdering());
    }

    private const string CentroDeAsignacion = "Planta Norte";

    /// <summary>
    /// Cadena real con una Asignación (#1988): el Trabajador y su Empresa existen y están dentro del ámbito en todos los
    /// mundos; el Cliente empresarial y el Centro de Centros_Plataformas (mismo nombre) y la Asignación activa existen solo
    /// si <paramref name="existente"/>, y quedan dentro del ámbito solo si <paramref name="visible"/>.
    /// </summary>
    private static async Task<CaeManager.Application.Importacion.PlanImportacionDto> AnalizadoAcotadoConCentroAsync(bool existente, bool visible)
    {
        var empresas = new EmpresasQueryContextFalso();
        var centros = new CentrosQueryContextFalso();
        var trabajadores = new TrabajadoresQueryContextFalso();
        var asignaciones = new AsignacionesQueryContextFalso();
        var empresa = new Empresa(EmpresaMatriz);
        var trabajador = CaeManager.Domain.Trabajadores.Trabajador.DeEmpresa(empresa.Id, "Marta", "Ruiz", DniValido);
        empresas.ListaEmpresas.Add(empresa);
        trabajadores.ListaTrabajadores.Add(trabajador);
        var cliente = Empresa.CrearComoCliente(CentroDeAsignacion, cif: "B12345674", esCritico: false, notas: null, ejecutivoUsuarioId: null);
        var centro = new CaeManager.Domain.Centros.Centro(cliente.Id, empresa.Id, CentroDeAsignacion);
        if (existente)
        {
            empresas.ListaEmpresas.Add(cliente);
            centros.ListaCentros.Add(centro);
            asignaciones.ListaAsignaciones.Add(new CaeManager.Domain.Asignaciones.Asignacion(trabajador.Id, centro.Id, new DateOnly(2026, 1, 1)));
        }

        var libro = NuevoLibroBase();
        EscribirTrabajadorValido(libro.Worksheets.Worksheet("Empleados"), fila: 4);
        ConfigurarUnCentro(libro, CentroDeAsignacion);
        var hojaAsignaciones = libro.Worksheets.Worksheet("Asignaciones");
        hojaAsignaciones.Cell(5, 1).Value = 1;
        hojaAsignaciones.Cell(5, 2).Value = "Marta";
        hojaAsignaciones.Cell(5, 3).Value = "Ruiz";
        hojaAsignaciones.Cell(5, 4).Value = "X";

        var parser = new ClosedXmlImportacionParser(
            asignaciones, centros, new DocumentosQueryContextFalso(),
            empresas, new TiposDocumentoQueryContextFalso(), trabajadores, Options.Create(OpcionesDePrueba()));
        var alcance = new AlcanceDatosServiceFalso(
            trabajadorIds: [trabajador.Id], empresaIdsParaGestion: [empresa.Id],
            clienteIds: visible ? [cliente.Id] : [], centroIdsParaGestion: visible ? [centro.Id] : []);
        var recorte = new CaeManager.Application.Importacion.RecorteDeAnalisisAlAmbito(
            new AutoridadAcotadaFalsa(), alcance, empresas, centros, trabajadores, asignaciones);

        using var flujo = new MemoryStream();
        libro.SaveAs(flujo);
        flujo.Position = 0;
        return await recorte.RecortarAsync(await parser.AnalizarAsync(flujo), default);
    }

    [Fact]
    public async Task Con_autoridad_acotada_el_Centro_de_una_Asignacion_fuera_de_ambito_da_el_mismo_plan_que_si_no_existiera()
    {
        // #1988: los recuentos del título de confirmación salen solo de los YaExiste de este plan
        // (Importacion.razor.cs, TotalACrear y AltasClienteCentroQueNoSeHaran), así que el plan igual los iguala también.
        var fuera = await AnalizadoAcotadoConCentroAsync(existente: true, visible: false);
        var inexistente = await AnalizadoAcotadoConCentroAsync(existente: false, visible: false);

        fuera.Should().BeEquivalentTo(inexistente, o => o.Excluding(p => p.OperacionId).WithStrictOrdering());
        fuera.Asignaciones.Should().ContainSingle("el control de que el archivo sí declara la Asignación");
        fuera.CentrosCitados![CentroDeAsignacion].Should().BeEmpty();
    }

    [Fact]
    public async Task Con_autoridad_acotada_control_el_Centro_visible_de_una_Asignacion_figura_como_existente()
    {
        var visible = await AnalizadoAcotadoConCentroAsync(existente: true, visible: true);

        visible.ClientesCentros.Should().ContainSingle().Which.YaExisteCentro.Should().BeTrue();
        visible.ClientesCentros.Single().YaExisteCliente.Should().BeTrue();
        visible.Asignaciones.Should().ContainSingle().Which.YaExiste.Should().BeTrue();
        visible.CentrosCitados![CentroDeAsignacion].Should().ContainSingle().Which.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Con_autoridad_acotada_control_el_Trabajador_y_la_Empresa_visibles_figuran_como_existentes()
    {
        var visible = await AnalizadoAcotadoAsync(existente: true, visible: true);

        visible.Trabajadores.Should().ContainSingle().Which.YaExiste.Should().BeTrue();
        visible.Empresas.Should().ContainSingle().Which.YaExiste.Should().BeTrue();
    }
}
