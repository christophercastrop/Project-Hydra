using System.Text.Json;
using CaeManager.Application.Plantillas.Commands.GenerarDocumentoIndividual;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Plantillas;
using CaeManager.Domain.RelacionesEmpresariales;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Plantillas;

/// <summary>
/// Dos reglas de la generación: el Centro elegido es del propietario del documento (Empresa o Cliente empresarial), y la
/// instantánea guarda el valor de cada campo aunque varios compartan etiqueta.
/// </summary>
public partial class GenerarDocumentoIndividualCommandHandlerTests
{
    // ------------------------------------------------------------- Etiquetas

    private static PlantillaElemento TextoFijo(Guid versionId, string etiqueta, string valor) =>
        new(versionId, TipoElementoPlantilla.Texto, 1, 0, 0, 10, 10, etiqueta, FuenteDatoPlantilla.Constante, valor);

    private static async Task<Dictionary<string, string?>> InstantaneaDeAsync(params (string Etiqueta, string Valor)[] campos)
    {
        var entorno = await ConstruirEntornoAsync();
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Juan", "Pérez", Dni);
        entorno.Trabajadores.ListaTrabajadores.Add(trabajador);
        Confirmar(entorno.Version, campos.Select(c => TextoFijo(entorno.Version.Id, c.Etiqueta, c.Valor)).ToList(), Guid.NewGuid());
        Result<GenerarDocumentoIndividualResultadoDto>? resultado = null;

        var generar = async () =>
        {
            resultado = await entorno.CrearHandler().Handle(
                new GenerarDocumentoIndividualCommand(entorno.Version.Id, trabajador.Id), CancellationToken.None);
        };

        await generar.Should().NotThrowAsync("una etiqueta repetida no impide generar el documento");
        resultado!.EsExitoso.Should().BeTrue();
        entorno.Documentos.Documentos.Should().ContainSingle();
        return JsonSerializer.Deserialize<Dictionary<string, string?>>(
            entorno.DocumentosGenerados.Lista.Should().ContainSingle().Subject.DatosUtilizadosJson)!;
    }

    [Fact]
    public async Task Dos_campos_con_la_misma_etiqueta_generan_el_documento_y_la_instantanea_guarda_los_dos_valores()
    {
        var datos = await InstantaneaDeAsync(("Observaciones", "primera"), ("Fecha", "hoy"), ("Observaciones", "segunda"));

        datos.Should().BeEquivalentTo(new Dictionary<string, string?>
        {
            ["Observaciones"] = "primera",
            ["Fecha"] = "hoy",
            ["Observaciones (2)"] = "segunda",
        });
    }

    [Fact]
    public async Task La_etiqueta_numerada_no_ocupa_el_nombre_de_otro_campo_que_ya_se_llama_asi()
    {
        var datos = await InstantaneaDeAsync(("X", "a"), ("X", "b"), ("X (2)", "c"), ("X", "d"));

        datos.Should().BeEquivalentTo(new Dictionary<string, string?>
        {
            ["X"] = "a",
            ["X (3)"] = "b",
            ["X (2)"] = "c",
            ["X (4)"] = "d",
        });
    }

    // --------------------------------------------------- Centro del propietario

    /// <summary>
    /// Un Centro con su titular, la Empresa que entra en él y la contratista principal por la que entra subcontratada,
    /// más un propietario sin relación con el Centro.
    /// </summary>
    private sealed record EscenarioCentro(
        Entorno Entorno, Centro Centro, Empresa Titular, Empresa EmpresaDelCentro, Empresa ContratistaPrincipal, Empresa Ajena, RelacionEmpresarial Entrada);

    private static async Task<EscenarioCentro> ConstruirEscenarioCentroAsync(AmbitoAplicacion ambito, bool centroFijo = false)
    {
        var tipo = new TipoDocumento("Plan de prevención", null, false, 1, ambito);
        var entorno = await ConstruirEntornoAsync(tipo, ambito);
        var titular = Empresa.CrearComoCliente("Titular SA", "B12345674", false, null, null);
        var contratista = Empresa.CrearComoCliente("Contratista principal SA", "B12345674", false, null, null);
        var empresaDelCentro = new Empresa("Montajes SL", "B12345674");
        var ajena = ambito == AmbitoAplicacion.Cliente
            ? Empresa.CrearComoCliente("Otro cliente SA", "B12345674", false, null, null)
            : new Empresa("Otra empresa SL", "B12345674");
        entorno.Empresas.ListaEmpresas.AddRange([titular, contratista, empresaDelCentro, ajena]);

        var centro = new Centro(titular.Id, empresaDelCentro.Id, "Centro Norte");
        var entrada = RelacionEmpresarial.Crear(empresaDelCentro.Id, contratista.Id, DateTime.UtcNow);
        centro.AnclarRelacionDeEntrada(entrada).EsExitoso.Should().BeTrue();
        entorno.Centros.ListaCentros.Add(centro);
        entorno.Empresas.ListaRelacionesEmpresariales.Add(entrada);

        if (centroFijo)
        {
            var plantilla = new PlantillaDocumento(
                OrigenPlantilla.Externa, "Plan del Centro Norte", ambito, FormatoOrigenPlantilla.PdfVisual, tipo.Id, centroId: centro.Id);
            entorno.Plantillas.Agregar(plantilla);
            var version = new PlantillaDocumentoVersion(plantilla.Id, 1, entorno.Version.ArchivoOriginalUrl!, new string('a', 64));
            entorno.Versiones.Agregar(version);
            Confirmar(version, [TextoFijo(version.Id, "Campo", "x")], Guid.NewGuid());
        }

        Confirmar(entorno.Version, [TextoFijo(entorno.Version.Id, "Campo", "x")], Guid.NewGuid());
        return new EscenarioCentro(entorno, centro, titular, empresaDelCentro, contratista, ajena, entrada);
    }

    private static async Task ComprobarRechazoSinArchivoAsync(EscenarioCentro escenario, Guid propietarioId, Guid? versionId = null)
    {
        var archivosAntes = escenario.Entorno.Almacenamiento.ArchivosGuardados;

        var resultado = await escenario.Entorno.CrearHandler().Handle(
            new GenerarDocumentoIndividualCommand(versionId ?? escenario.Entorno.Version.Id, propietarioId, CentroId: escenario.Centro.Id),
            CancellationToken.None);

        resultado.EsFallido.Should().BeTrue("el Centro no es de este propietario");
        resultado.Error.Codigo.Should().Be("Plantilla.CentroDeOtroPropietario");
        escenario.Entorno.Rellenador.UltimosElementos.Should().BeNull("se rechaza antes de rellenar el PDF");
        escenario.Entorno.Almacenamiento.ArchivosGuardados.Should().Be(archivosAntes, "se rechaza antes de guardar ningún archivo");
        escenario.Entorno.Documentos.Documentos.Should().BeEmpty();
        escenario.Entorno.UnitOfWork.VecesGuardado.Should().Be(0);
    }

    private static async Task ComprobarGeneradoAsync(EscenarioCentro escenario, Guid propietarioId, Guid? versionId = null)
    {
        var resultado = await escenario.Entorno.CrearHandler().Handle(
            new GenerarDocumentoIndividualCommand(versionId ?? escenario.Entorno.Version.Id, propietarioId, CentroId: escenario.Centro.Id),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        escenario.Entorno.DocumentosGenerados.Lista.Should().ContainSingle().Which.CentroId.Should().Be(escenario.Centro.Id);
    }

    [Theory]
    [InlineData(AmbitoAplicacion.Empresa)]
    [InlineData(AmbitoAplicacion.Cliente)]
    public async Task Un_Centro_de_otro_propietario_se_rechaza_antes_de_guardar_ningun_archivo(AmbitoAplicacion ambito)
    {
        var escenario = await ConstruirEscenarioCentroAsync(ambito);

        await ComprobarRechazoSinArchivoAsync(escenario, escenario.Ajena.Id);
    }

    [Fact]
    public async Task La_Empresa_que_entra_en_el_Centro_genera_su_documento_con_el()
    {
        var escenario = await ConstruirEscenarioCentroAsync(AmbitoAplicacion.Empresa);

        await ComprobarGeneradoAsync(escenario, escenario.EmpresaDelCentro.Id);
    }

    /// <summary>
    /// Una Empresa también trabaja en un Centro cuya Empresa es otra: lo dicen las Asignaciones activas de sus Trabajadores.
    /// Con la Asignación dada de baja deja de trabajar en él.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_Empresa_con_Trabajadores_asignados_en_el_Centro_genera_su_documento_con_el(bool asignacionActiva)
    {
        var escenario = await ConstruirEscenarioCentroAsync(AmbitoAplicacion.Empresa);
        var trabajador = Trabajador.DeEmpresa(escenario.Ajena.Id, "Juan", "Pérez", "77189989B");
        escenario.Entorno.Trabajadores.ListaTrabajadores.Add(trabajador);
        var asignacion = new Asignacion(trabajador.Id, escenario.Centro.Id, new DateOnly(2026, 1, 1));
        if (!asignacionActiva)
            asignacion.DarDeBaja(new DateOnly(2026, 2, 1));
        escenario.Entorno.Asignaciones.Asignaciones.Add(asignacion);

        if (asignacionActiva)
            await ComprobarGeneradoAsync(escenario, escenario.Ajena.Id);
        else
            await ComprobarRechazoSinArchivoAsync(escenario, escenario.Ajena.Id);
    }

    [Fact]
    public async Task Los_Trabajadores_de_otra_Empresa_asignados_en_el_Centro_no_se_lo_abren_a_esta()
    {
        var escenario = await ConstruirEscenarioCentroAsync(AmbitoAplicacion.Empresa);
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Juan", "Pérez", "77189989B");
        escenario.Entorno.Trabajadores.ListaTrabajadores.Add(trabajador);
        escenario.Entorno.Asignaciones.Asignaciones.Add(new Asignacion(trabajador.Id, escenario.Centro.Id, new DateOnly(2026, 1, 1)));

        await ComprobarRechazoSinArchivoAsync(escenario, escenario.Ajena.Id);
    }

    [Fact]
    public async Task El_titular_del_Centro_genera_su_documento_con_el()
    {
        var escenario = await ConstruirEscenarioCentroAsync(AmbitoAplicacion.Cliente);

        await ComprobarGeneradoAsync(escenario, escenario.Titular.Id);
    }

    /// <summary>Subcontrata: la contratista principal es Cliente empresarial de la Empresa en ese Centro, aunque no sea su titular.</summary>
    [Fact]
    public async Task La_contratista_principal_por_la_que_se_entra_en_el_Centro_genera_su_documento_con_el()
    {
        var escenario = await ConstruirEscenarioCentroAsync(AmbitoAplicacion.Cliente);

        await ComprobarGeneradoAsync(escenario, escenario.ContratistaPrincipal.Id);
    }

    [Fact]
    public async Task Con_la_relacion_de_entrada_cerrada_la_contratista_principal_ya_no_usa_ese_Centro()
    {
        var escenario = await ConstruirEscenarioCentroAsync(AmbitoAplicacion.Cliente);
        escenario.Entrada.Cerrar(DateTime.UtcNow);

        await ComprobarRechazoSinArchivoAsync(escenario, escenario.ContratistaPrincipal.Id);
    }

    [Fact]
    public async Task Una_plantilla_de_un_Centro_la_genera_la_Empresa_de_ese_Centro_y_ninguna_otra()
    {
        var escenario = await ConstruirEscenarioCentroAsync(AmbitoAplicacion.Empresa, centroFijo: true);
        var deCentroFijo = escenario.Entorno.Versiones.Lista.Single(v => v.Id != escenario.Entorno.Version.Id).Id;

        await ComprobarRechazoSinArchivoAsync(escenario, escenario.Ajena.Id, deCentroFijo);
        await ComprobarGeneradoAsync(escenario, escenario.EmpresaDelCentro.Id, deCentroFijo);
    }
}
