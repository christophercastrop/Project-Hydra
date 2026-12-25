using CaeManager.Application.HerramientasPdf;
using static CaeManager.Infrastructure.HerramientasPdf.LectorObjetosPdf;

namespace CaeManager.Infrastructure.HerramientasPdf;

/// <summary>
/// Si un PDF puede llevar algo más que páginas que se miran: código, acciones que abren un programa, un archivo o un envío,
/// archivos adjuntos, multimedia o formularios XFA. Los enlaces a otra página y a una dirección web o de correo se admiten.
///
/// <para>
/// Mira todos los objetos escritos en el archivo (<see cref="LectorObjetosPdf"/>), los use quien los use: también los de
/// revisiones anteriores, los sueltos y los que solo nombra una tabla que PDFsharp no lee.
/// </para>
///
/// <para>
/// Falla en cerrado: lo que no se puede leer cuenta como contenido activo. Un falso positivo solo hace que el archivo se
/// reescriba con aviso. No es un antivirus: no mira el contenido de imágenes ni de fuentes.
/// </para>
/// </summary>
internal static class ContenidoActivoPdf
{
    /// <summary>Claves que solo existen para llevar código, acciones automáticas, archivos o multimedia.</summary>
    private static readonly HashSet<string> Claves = new(StringComparer.Ordinal)
    {
        "/JS", "/JavaScript", "/AA", "/EmbeddedFiles", "/EF", "/UF", "/AF", "/XFA", "/Collection", "/Renditions", "/Launch",
        "/RichMediaContent", "/RichMediaSettings", "/Movie", "/Sound", "/FFilter", "/FDecodeParms",
    };

    /// <summary>
    /// Nombres con el mismo significado, estén donde estén: una acción puede tener su <c>/S</c> en otro objeto. Son todas las
    /// acciones de ISO 32000-2 § 12.6.4 salvo ir a un sitio del propio documento, abrir una dirección y las transiciones.
    /// </summary>
    private static readonly HashSet<string> Nombres = new(StringComparer.Ordinal)
    {
        "/JavaScript", "/Launch", "/SubmitForm", "/ImportData", "/ResetForm", "/GoToR", "/GoToE", "/GoTo3DView", "/Rendition",
        "/Movie", "/Sound", "/RichMedia", "/RichMediaExecute", "/Thread", "/Hide", "/Named", "/SetOCGState", "/3D", "/Screen",
        "/FileAttachment", "/EmbeddedFile", "/Filespec", "/PS",
    };

    private static readonly string[] EsquemasDeEnlace = ["http://", "https://", "mailto:", "tel:"];

    public static bool PuedeLlevar(byte[] pdf, PresupuestoLecturaPdf presupuesto)
    {
        var activo = false;
        var cifrado = false;
        var conDirecciones = false;
        var leido = LectorObjetosPdf.LeerTodos(pdf, valor => activo |= EsActivo(valor),
            LimitesUnionPdf.MaximoObjetosPorPdf, LimitesUnionPdf.MaximoBytesEstructuraPorPdf, presupuesto);

        // En un PDF protegido las cadenas están cifradas: de una dirección no se puede decir adónde lleva.
        return !leido || activo || (cifrado && conDirecciones);

        bool EsActivo(object valor)
        {
            presupuesto.Gastar(1);
            return valor switch
            {
                Nombre nombre => Nombres.Contains(nombre.Valor),
                Lista lista => lista.Elementos.Exists(EsActivo),
                Diccionario diccionario => diccionario.Elementos.Exists(e => EsActiva(e.Key, e.Value)),
                _ => false,
            };
        }

        bool EsActiva(string clave, object valor)
        {
            cifrado |= clave == "/Encrypt";
            conDirecciones |= clave == "/URI";
            return Claves.Contains(clave) || EsActivo(valor) || clave switch
            {
                // En una anotación es un número; lo demás es el nombre de un archivo externo, o puede serlo.
                "/F" => valor is not Simple,
                // Como diccionario es la base que se antepone a las demás direcciones, y las cambia.
                "/URI" => valor is not Texto direccion || !EsEnlaceAdmitido(direccion.Valor),
                "/A" or "/PA" or "/OpenAction" or "/Next" => EsAccionNoAdmitida(valor),
                _ => false,
            };
        }
    }

    /// <summary>
    /// Una acción es un diccionario con <c>/S</c>, o una lista de ellas en <c>/Next</c>. Sin <c>/S</c> es otra cosa (un destino,
    /// los atributos de un elemento de estructura). La que está en otro objeto se reconoce por su nombre.
    /// </summary>
    private static bool EsAccionNoAdmitida(object valor) => valor switch
    {
        Diccionario accion => accion.De("/S").Any(tipo => tipo is not Nombre { Valor: "/GoTo" or "/URI" }),
        Lista lista => lista.Elementos.Exists(elemento => elemento is Diccionario && EsAccionNoAdmitida(elemento)),
        _ => false,
    };

    /// <summary>
    /// Sin esquema es una dirección escrita a medias («www.ejemplo.es»); una ruta de red o de disco lleva «\», «:» o empieza
    /// por «/». Con blancos o caracteres de control por medio, cada lector la entiende a su manera.
    /// </summary>
    private static bool EsEnlaceAdmitido(string direccion) =>
        EsquemasDeEnlace.Any(esquema => direccion.StartsWith(esquema, StringComparison.OrdinalIgnoreCase))
        || (direccion.All(c => c is > ' ' and < '\x7F' and not (':' or '\\')) && !direccion.StartsWith('/'));
}
