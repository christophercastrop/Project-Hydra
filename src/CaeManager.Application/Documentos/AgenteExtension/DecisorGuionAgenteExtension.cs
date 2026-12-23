using System.Text.RegularExpressions;
using CaeManager.Application.Common;
using CaeManager.Domain.Common;

namespace CaeManager.Application.Documentos.AgenteExtension;

/// <summary>
/// El decisor sin IA de la demostración local: reconoce por sus etiquetas las páginas del portal ficticio y propone el
/// siguiente paso. No llama a ningún servicio externo. Sus propuestas pasan por <see cref="ReglasAgenteExtension"/> igual que
/// las del modelo, y ante una página que no reconoce pide ayuda.
/// </summary>
public sealed partial class DecisorGuionAgenteExtension : IDecisorAgenteExtension
{
    private static readonly IReadOnlyDictionary<string, string> CamposDelAlta = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["dni"] = "dni",
        ["nombre"] = "nombre",
        ["apellidos"] = "apellidos",
        ["puesto"] = "puesto",
        ["correo electronico"] = "email",
        ["telefono"] = "telefono",
    };

    [GeneratedRegex(@"\([^)]*\)")]
    private static partial Regex Parentesis();

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex Separadores();

    public Task<Result<PropuestaDecisorAgente>> DecidirAsync(PeticionDecisorAgente peticion, CancellationToken cancellationToken = default) =>
        Task.FromResult(Result.Exito(Decidir(peticion)));

    private static PropuestaDecisorAgente Decidir(PeticionDecisorAgente peticion)
    {
        var (lectura, datos) = (peticion.Lectura, peticion.Datos);
        if (peticion.AnteriorFallida)
            return Ayuda("La última acción no se ha podido hacer. Revísala y continúa tú.");
        if (string.IsNullOrWhiteSpace(datos.Dni))
            return Ayuda("El Trabajador no tiene DNI en TALVEG.");

        var titulo = Normalizar(lectura.Titulo);
        var texto = Normalizar(lectura.Texto);
        var quedan = datos.Documentos.Any(d => !d.Adjuntado);

        if (titulo.Contains("documento rechazado", StringComparison.Ordinal))
            return Ayuda("El portal ha rechazado el documento.");
        if (titulo.Contains("documento recibido", StringComparison.Ordinal))
            return quedan ? PulsarEnlace(lectura, "volver a la ficha del trabajador") : Terminar();

        if (Buscar(lectura, "archivo") is { } archivo)
            return Subir(lectura, datos, archivo);
        if (Buscar(lectura, "lista", "centro") is { } centros && Buscar(lectura, "boton", "asignar") is { } asignar)
            return Asignar(lectura, datos, centros, asignar);
        if (Buscar(lectura, "boton", "dar de alta") is { } alta)
            return DarDeAlta(lectura, datos, alta);
        if (Buscar(lectura, "texto", "dni del trabajador") is { } dni && Buscar(lectura, "boton", "buscar") is { } buscar)
            return BuscarTrabajador(lectura, datos, texto, dni, buscar);

        var sinCentro = Buscar(lectura, "enlace", "asignar a un centro");
        if (sinCentro is null && Buscar(lectura, "enlace", "cambiar de centro") is null)
            return Ayuda("No reconozco esta página del portal.");
        if (!EsDelTrabajador(lectura, datos))
            return Ayuda("La ficha abierta no es la del Trabajador de la tarea.");
        if (sinCentro is not null)
            return Pulsar(sinCentro);
        if (!texto.Contains($"centro {Normalizar(datos.Centro)} cambiar de centro", StringComparison.Ordinal))
            return Ayuda($"El Trabajador está en otro Centro en el portal, no en {datos.Centro}.");

        return quedan ? PulsarEnlace(lectura, "subir documento") : Terminar();
    }

    private static PropuestaDecisorAgente BuscarTrabajador(
        LecturaAgente lectura, DatosTareaAgente datos, string texto, ElementoLeido dni, ElementoLeido buscar)
    {
        if (texto.Contains("trabajador encontrado", StringComparison.Ordinal)
            && Buscar(lectura, "enlace", Normalizar(datos.Trabajador)) is { } ficha)
            return Pulsar(ficha);
        if (texto.Contains($"no hay ningun trabajador con el dni {Normalizar(datos.Dni)}", StringComparison.Ordinal))
            return PulsarEnlace(lectura, "dar de alta");
        if (texto.Contains("no tiene un formato valido", StringComparison.Ordinal))
            return Ayuda("El portal no admite el DNI del Trabajador.");

        return Igual(dni.Valor, datos.Dni) ? Pulsar(buscar) : Rellenar(dni, "dni");
    }

    private static PropuestaDecisorAgente DarDeAlta(LecturaAgente lectura, DatosTareaAgente datos, ElementoLeido alta)
    {
        if (Buscar(lectura, "enlace", "ver la ficha existente") is { } existente)
            return Pulsar(existente);

        foreach (var campo in Elementos(lectura).Where(e => e.Tipo == "texto" && e.Formulario == alta.Formulario))
        {
            var dato = CamposDelAlta.GetValueOrDefault(Normalizar(campo.Etiqueta));
            var valor = dato is null ? null : datos.Valores.GetValueOrDefault(dato);
            var vacio = string.IsNullOrWhiteSpace(campo.Valor);

            if (dato is not null && valor is not null)
            {
                if (vacio)
                    return Rellenar(campo, dato);
                if (!Igual(campo.Valor, valor))
                    return Ayuda($"El campo «{campo.Etiqueta}» trae un dato distinto del que tiene TALVEG.");
            }
            else if (vacio && campo.Etiqueta?.Contains("opcional", StringComparison.OrdinalIgnoreCase) != true)
            {
                return Ayuda($"El alta pide «{campo.Etiqueta}» y TALVEG no lo tiene.");
            }
        }

        return Pulsar(alta, ClasesConfirmacionAgente.Alta);
    }

    private static PropuestaDecisorAgente Asignar(LecturaAgente lectura, DatosTareaAgente datos, ElementoLeido centros, ElementoLeido asignar)
    {
        if (!EsDelTrabajador(lectura, datos))
            return Ayuda("La asignación abierta no es la del Trabajador de la tarea.");
        if (Igual(Elegida(centros), datos.Centro))
            return Pulsar(asignar, ClasesConfirmacionAgente.Asignacion);

        return Opcion(centros, datos.Centro) is { } opcion
            ? Elegir(centros, opcion)
            : Ayuda($"El portal no tiene el Centro {datos.Centro}.");
    }

    private static PropuestaDecisorAgente Subir(LecturaAgente lectura, DatosTareaAgente datos, ElementoLeido archivo)
    {
        if (Buscar(lectura, "lista", "requisito") is not { } requisitos || Buscar(lectura, "boton", "enviar documento") is not { } enviar)
            return Ayuda("No reconozco esta página de subida.");
        if (!EsDelTrabajador(lectura, datos))
            return Ayuda("La subida abierta no es la del Trabajador de la tarea.");

        var elegido = Elegida(requisitos);
        if (!string.IsNullOrWhiteSpace(archivo.Valor))
        {
            // Solo se envía el archivo que ha puesto esta tarea, y en el requisito al que corresponde.
            return datos.Documentos.Any(d => d.Adjuntado && Igual(d.Nombre, elegido))
                ? Pulsar(enviar, ClasesConfirmacionAgente.Envio)
                : Ayuda("El archivo adjunto no corresponde al requisito elegido.");
        }

        var pendientes = datos.Documentos.Where(d => !d.Adjuntado).ToList();
        if (pendientes.Count == 0)
            return Terminar();
        if (pendientes.FirstOrDefault(d => Igual(d.Nombre, elegido)) is { } documento)
            return new PropuestaDecisorAgente(TiposAccionAgente.Adjuntar, archivo.Ref, Documento: documento.Alias);

        return Opcion(requisitos, pendientes[0].Nombre) is { } opcion
            ? Elegir(requisitos, opcion)
            : Ayuda($"El portal no pide «{pendientes[0].Nombre}».");
    }

    private static IEnumerable<ElementoLeido> Elementos(LecturaAgente lectura) =>
        (lectura.Elementos ?? []).Where(e => !e.Deshabilitado);

    private static ElementoLeido? Buscar(LecturaAgente lectura, string tipo, string? etiqueta = null) =>
        Elementos(lectura).FirstOrDefault(e => e.Tipo == tipo && (etiqueta is null || Normalizar(e.Etiqueta) == etiqueta));

    private static bool EsDelTrabajador(LecturaAgente lectura, DatosTareaAgente datos) =>
        ReglasAgenteExtension.SoloContieneAlTrabajador(ReglasAgenteExtension.DocumentosDeIdentidad(lectura.Texto), datos.Dni);

    private static string? Elegida(ElementoLeido lista) =>
        lista.Opciones?.FirstOrDefault(o => o.Ref == lista.Valor)?.Texto ?? lista.Valor;

    private static OpcionLeida? Opcion(ElementoLeido lista, string texto) =>
        lista.Opciones?.FirstOrDefault(o => Igual(o.Texto, texto));

    private static bool Igual(string? uno, string? otro) => Normalizar(uno) is { Length: > 0 } texto && texto == Normalizar(otro);

    // Sin tildes, en minúsculas, sin las aclaraciones entre paréntesis y con un espacio entre palabras.
    private static string Normalizar(string? texto) =>
        Separadores().Replace(TextoDeBusqueda.Normalizar(Parentesis().Replace(texto ?? string.Empty, " ")).ToLowerInvariant(), " ").Trim();

    private static PropuestaDecisorAgente PulsarEnlace(LecturaAgente lectura, string etiqueta) =>
        Buscar(lectura, "enlace", etiqueta) is { } enlace ? Pulsar(enlace) : Ayuda("No encuentro cómo seguir en esta página.");

    private static PropuestaDecisorAgente Pulsar(ElementoLeido elemento, string? clase = null) =>
        new(TiposAccionAgente.Pulsar, elemento.Ref, Clase: clase);

    private static PropuestaDecisorAgente Rellenar(ElementoLeido campo, string dato) =>
        new(TiposAccionAgente.Rellenar, campo.Ref, Dato: dato);

    private static PropuestaDecisorAgente Elegir(ElementoLeido lista, OpcionLeida opcion) =>
        new(TiposAccionAgente.Elegir, lista.Ref, opcion.Ref);

    private static PropuestaDecisorAgente Terminar() =>
        new(TiposAccionAgente.Terminar, Motivo: "Todos los documentos pendientes de la tarea están enviados.");

    private static PropuestaDecisorAgente Ayuda(string motivo) => new(TiposAccionAgente.PedirAyuda, Motivo: motivo);
}