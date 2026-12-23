using CaeManager.Application.Documentos.AgenteExtension;
using FluentAssertions;
using static CaeManager.Application.Tests.Documentos.AgenteExtension.ReglasAgenteExtensionTests;

namespace CaeManager.Application.Tests.Documentos.AgenteExtension;

/// <summary>Las páginas son las del portal ficticio de la demostración, con sus etiquetas.</summary>
public class DecisorGuionAgenteExtensionTests
{
    private static readonly ElementoLeido CampoDni = new("dni", "texto", "DNI del Trabajador", "f1", "");
    private static readonly ElementoLeido Buscar = new("buscar", "boton", "Buscar", "f1");
    private static readonly ElementoLeido Archivo = new("archivo", "archivo", "Documento (máximo 2 MB)", "f1", "");
    private static readonly ElementoLeido Enviar = new("enviar", "boton", "Enviar documento", "f1");
    private static readonly ElementoLeido Requisitos = new("req", "lista", "Requisito", "f1", "Contrato de Trabajo",
        [new OpcionLeida("o1", "Formación PRL del puesto"), new OpcionLeida("o2", "Contrato de Trabajo")]);
    private static readonly ElementoLeido Centros = new("centro", "lista", "Centro", "f1", "",
        [new OpcionLeida("o0", "Elige un Centro"), new OpcionLeida("o1", "Centro Demo Norte")]);
    private static readonly ElementoLeido SubirUno = new("subir", "enlace", "Subir documento");
    private static readonly ElementoLeido CambiarCentro = new("cambiar", "enlace", "Cambiar de Centro");

    private static async Task<PropuestaDecisorAgente> DecidirAsync(
        string titulo, string texto, ElementoLeido[] elementos, DatosTareaAgente? datos = null, bool anteriorFallida = false)
    {
        var lectura = new LecturaAgente("http://localhost:5190/agente", titulo + " · Portal CAE ficticio", texto,
            [new FormularioLeido("f1", "post", texto, "h")], elementos);
        return (await new DecisorGuionAgenteExtension().DecidirAsync(
            new PeticionDecisorAgente("", "", "", false, lectura, datos ?? Datos, anteriorFallida))).Valor;
    }

    private static DatosTareaAgente ConAdjuntados(params string[] alias) =>
        Datos with { Documentos = [.. Datos.Documentos.Select(d => d with { Adjuntado = alias.Contains(d.Alias) })] };

    [Fact]
    public async Task Busca_por_DNI_y_si_no_aparece_entra_en_el_alta()
    {
        ElementoLeido[] pagina = [CampoDni, Buscar, new("reiniciar", "boton", "Empezar de cero", "f2")];
        (await DecidirAsync("Buscar Trabajador", "", pagina)).Should().Be(new PropuestaDecisorAgente(TiposAccionAgente.Rellenar, "dni", Dato: "dni"));

        ElementoLeido[] relleno = [CampoDni with { Valor = Dni }, Buscar];
        (await DecidirAsync("Buscar Trabajador", "", relleno)).Ref.Should().Be("buscar");

        (await DecidirAsync("Buscar Trabajador", $"No hay ningún Trabajador con el DNI {Dni} en este portal.",
            [.. relleno, new("alta", "enlace", "Dar de alta")])).Ref.Should().Be("alta");
        (await DecidirAsync("Buscar Trabajador", "Trabajador encontrado: Lucía Prado Ferrer",
            [.. relleno, new("ficha", "enlace", "Lucía Prado Ferrer")])).Ref.Should().Be("ficha");
    }

    [Fact]
    public async Task El_alta_rellena_lo_que_hay_deja_vacio_lo_opcional_y_envia()
    {
        ElementoLeido Campo(string referencia, string etiqueta, string valor) => new(referencia, "texto", etiqueta, "f1", valor);
        ElementoLeido boton = new("alta", "boton", "Dar de alta", "f1");

        (await DecidirAsync("Dar de alta", "", [Campo("a", "DNI", Dni), Campo("b", "Nombre", ""), boton])).Dato.Should().Be("nombre");
        (await DecidirAsync("Dar de alta", "", [Campo("a", "DNI", Dni), Campo("b", "Correo electrónico (opcional)", ""), boton])).Dato.Should().Be("email");
        (await DecidirAsync("Dar de alta", "", [Campo("a", "DNI", Dni), Campo("b", "Puesto (opcional)", ""), boton]))
            .Should().Be(new PropuestaDecisorAgente(TiposAccionAgente.Pulsar, "alta", Clase: ClasesConfirmacionAgente.Alta));
        (await DecidirAsync("Dar de alta", "", [Campo("a", "DNI", DniAjeno), boton])).Tipo.Should().Be(TiposAccionAgente.PedirAyuda);
        (await DecidirAsync("Dar de alta", "", [Campo("a", "Número de la Seguridad Social", ""), boton])).Tipo.Should().Be(TiposAccionAgente.PedirAyuda);
    }

    [Fact]
    public async Task Asigna_al_Centro_de_la_tarea_y_a_ningun_otro()
    {
        ElementoLeido boton = new("asignar", "boton", "Asignar", "f1");

        (await DecidirAsync("Asignar a un Centro", $"DNI {Dni}", [Centros, boton]))
            .Should().Be(new PropuestaDecisorAgente(TiposAccionAgente.Elegir, "centro", "o1"));
        (await DecidirAsync("Asignar a un Centro", $"DNI {Dni}", [Centros with { Valor = "Centro Demo Norte" }, boton])).Ref.Should().Be("asignar");
        (await DecidirAsync("Asignar a un Centro", $"DNI {Dni}", [Centros with { Opciones = [new OpcionLeida("o9", "Otro Centro")] }, boton]))
            .Tipo.Should().Be(TiposAccionAgente.PedirAyuda);
    }

    [Fact]
    public async Task En_la_ficha_asigna_sube_o_termina_segun_lo_que_falte()
    {
        var ficha = $"DNI {Dni} Centro: Centro Demo Norte · Cambiar de Centro";

        (await DecidirAsync("Ficha del Trabajador", $"DNI {Dni}", [new("asignar", "enlace", "Asignar a un Centro")])).Ref.Should().Be("asignar");
        (await DecidirAsync("Ficha del Trabajador", ficha, [CambiarCentro, SubirUno])).Ref.Should().Be("subir");
        (await DecidirAsync("Ficha del Trabajador", ficha, [CambiarCentro, SubirUno], ConAdjuntados("d1", "d2"))).Tipo.Should().Be(TiposAccionAgente.Terminar);
        (await DecidirAsync("Ficha del Trabajador", ficha.Replace("Demo Norte", "Ajeno"), [CambiarCentro, SubirUno])).Tipo.Should().Be(TiposAccionAgente.PedirAyuda);
        (await DecidirAsync("Ficha del Trabajador", ficha.Replace(Dni, DniAjeno), [CambiarCentro, SubirUno])).Tipo.Should().Be(TiposAccionAgente.PedirAyuda);
    }

    [Fact]
    public async Task Adjunta_cada_documento_en_su_requisito_y_lo_envia()
    {
        ElementoLeido[] pagina = [Requisitos, Archivo, Enviar];
        ElementoLeido[] conArchivo = [Requisitos, Archivo with { Valor = "documento.pdf" }, Enviar];

        (await DecidirAsync("Subir documento", $"DNI: {Dni}", pagina)).Documento.Should().Be("d2");
        (await DecidirAsync("Subir documento", $"DNI: {Dni}", pagina, ConAdjuntados("d2"))).OpcionRef.Should().Be("o1");
        (await DecidirAsync("Subir documento", $"DNI: {Dni}", conArchivo, ConAdjuntados("d2"))).Ref.Should().Be("enviar");
        (await DecidirAsync("Subir documento", $"DNI: {Dni}", conArchivo)).Tipo.Should().Be(TiposAccionAgente.PedirAyuda, "ese archivo no lo ha puesto la tarea");
    }

    [Fact]
    public async Task Tras_un_envio_vuelve_a_la_ficha_mientras_quede_algo()
    {
        ElementoLeido[] pagina = [new("volver", "enlace", "Volver a la ficha del Trabajador")];

        (await DecidirAsync("Documento recibido", "", pagina, ConAdjuntados("d2"))).Ref.Should().Be("volver");
        (await DecidirAsync("Documento recibido", "", pagina, ConAdjuntados("d1", "d2"))).Tipo.Should().Be(TiposAccionAgente.Terminar);
        (await DecidirAsync("Documento rechazado", "", pagina)).Tipo.Should().Be(TiposAccionAgente.PedirAyuda);
    }

    [Fact]
    public async Task Pide_ayuda_si_no_reconoce_la_pagina_o_si_la_accion_anterior_fallo()
    {
        (await DecidirAsync("Mantenimiento", "Vuelve más tarde", [])).Tipo.Should().Be(TiposAccionAgente.PedirAyuda);
        (await DecidirAsync("Buscar Trabajador", "", [CampoDni, Buscar], anteriorFallida: true)).Tipo.Should().Be(TiposAccionAgente.PedirAyuda);
    }
}