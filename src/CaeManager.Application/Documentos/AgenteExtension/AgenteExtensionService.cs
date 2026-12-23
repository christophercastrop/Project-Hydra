using CaeManager.Application.Common;
using CaeManager.Application.Cumplimiento;
using CaeManager.Application.Documentos.Queries.ObtenerAcreditacionesPorProveedor;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresaPorId;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadorPorId;
using CaeManager.Domain.Common;
using MediatR;

namespace CaeManager.Application.Documentos.AgenteExtension;

/// <summary>
/// La tarea del agente de la extensión: dar de alta a un Trabajador en la plataforma CAE de terceros, asignarlo a su Centro
/// y subir sus Acreditaciones pendientes, un paso cada vez y con confirmación humana antes de cada envío.
///
/// <para>
/// El alcance no se hereda del estado. Abrir, dar un paso y confirmar repiten <see cref="ObtenerAcreditacionesPorProveedorQuery"/>
/// —la misma consulta que alimenta la lista de pendientes de la extensión, con su cartera— y releen la ficha del Trabajador:
/// lo que ya no salga de ahí ha dejado de ser de la tarea. También se comprueba en cada paso la instrucción de tratamiento
/// con IA del Tenant propietario, antes de enviar nada al proveedor.
/// </para>
/// </summary>
public sealed class AgenteExtensionService(
    IMediator mediator, IInstruccionTratamientoIaService instruccionTratamientoIa, IDecisorAgenteExtension decisor)
{
    public const string CodigoNoEncontrada = "AgenteExtension.NoEncontrada";
    public const string CodigoEstadoInvalido = "AgenteExtension.EstadoInvalido";
    public const string CodigoPeticionInvalida = "AgenteExtension.PeticionInvalida";
    public const string CodigoModeloNoDisponible = "AgenteExtension.ModeloNoDisponible";

    private const int IntentosConModeloHabitual = 2;
    private const int MaximoHistorial = 10;

    public static readonly Error NoEncontrada = Error.Crear(CodigoNoEncontrada, "La tarea no está disponible.");
    public static readonly Error EstadoInvalido = Error.Crear(CodigoEstadoInvalido, "La tarea ha caducado o no es tuya. Ábrela de nuevo.");
    public static readonly Error PeticionInvalida = Error.Crear(CodigoPeticionInvalida, "La petición no es válida.");
    private static readonly Error ModeloNoDisponible = Error.Crear(CodigoModeloNoDisponible, "El agente no ha podido decidir el siguiente paso.");

    public async Task<Result<AperturaTareaAgente>> AbrirAsync(
        Guid acreditacionId, string? dominio, Guid usuarioId, Guid tenantId, Guid? asignacionOperacionId,
        CancellationToken cancellationToken = default)
    {
        var host = ResolucionProveedorPlataformaCaeService.ExtraerHost(dominio);
        if (acreditacionId == Guid.Empty || host is null)
            return Result.Fallo<AperturaTareaAgente>(PeticionInvalida);

        if (!await instruccionTratamientoIa.EstaHabilitadaAsync(tenantId, cancellationToken))
            return Result.Fallo<AperturaTareaAgente>(NoEncontrada);

        var proveedores = await ObtenerPendientesAsync(cancellationToken);
        var proveedor = proveedores.FirstOrDefault(p => Documentos(p).Any(d => d.AcreditacionId == acreditacionId));
        if (proveedor is null || !EsPortalDe(proveedor, host))
            return Result.Fallo<AperturaTareaAgente>(NoEncontrada);

        var origen = Documentos(proveedor).First(d => d.AcreditacionId == acreditacionId);
        if (origen is not { TrabajadorId: { } trabajadorId, CentroId: { } centroId })
            return Result.Fallo<AperturaTareaAgente>(NoEncontrada);

        var acreditaciones = Documentos(proveedor)
            .Where(d => d.TrabajadorId == trabajadorId && d.CentroId == centroId)
            .Select(d => d.AcreditacionId).Distinct()
            .OrderByDescending(id => id == acreditacionId).ThenBy(id => id)
            .ToList();
        var estado = new EstadoTareaAgente(
            Guid.NewGuid(), usuarioId, tenantId, asignacionOperacionId, proveedor.ProveedorPlataformaCaeId, centroId, trabajadorId,
            acreditaciones, [], 0, 0, []);

        var datos = await CargarDatosAsync(estado, proveedor, cancellationToken);
        return datos is null
            ? Result.Fallo<AperturaTareaAgente>(NoEncontrada)
            : Result.Exito(new AperturaTareaAgente(
                estado, new ResumenTareaAgente(datos.Trabajador, datos.Centro, datos.Plataforma, datos.Documentos)));
    }

    public async Task<Result<PasoTareaAgente>> DarPasoAsync(
        EstadoTareaAgente estado, LecturaAgente? lectura, ResultadoAnteriorAgente? anterior, CancellationToken cancellationToken = default)
    {
        if (!ReglasAgenteExtension.EsLecturaValida(lectura))
            return Result.Fallo<PasoTareaAgente>(PeticionInvalida);
        if (!await instruccionTratamientoIa.EstaHabilitadaAsync(estado.TenantId, cancellationToken))
            return Result.Fallo<PasoTareaAgente>(NoEncontrada);

        // Un paso nuevo descarta la confirmación que quedara sin contestar: habla de una página anterior.
        estado = AnotarResultado(estado, anterior) with { Paso = estado.Paso + 1, Confirmacion = null };

        var proveedor = await ObtenerProveedorAsync(estado, cancellationToken);
        var datos = proveedor is null ? null : await CargarDatosAsync(estado, proveedor, cancellationToken);
        if (datos is null)
        {
            // Subidos y anotados todos los documentos ya no queda ninguno pendiente: la tarea ha terminado.
            return estado.Adjuntadas.Count > 0
                ? Responder(estado, new AccionAgente(TiposAccionAgente.Terminar, Motivo: "No quedan documentos pendientes en esta tarea."), "Tarea terminada")
                : Result.Fallo<PasoTareaAgente>(NoEncontrada);
        }

        // Regla 5: el tope se cumple sin consultar al modelo.
        if (estado.Paso > ReglasAgenteExtension.TopePasos)
        {
            return Responder(estado with { Paso = ReglasAgenteExtension.TopePasos },
                new AccionAgente(TiposAccionAgente.PedirAyuda, Motivo: "He llegado al máximo de pasos de la tarea. Continúa tú desde aquí."), "Necesita ayuda");
        }

        // Fuera del portal declarado no se lee ni se envía al modelo lo que haya en la pestaña.
        if (ResolucionProveedorPlataformaCaeService.ExtraerHost(lectura!.Url) is not { } host || !EsPortalDe(proveedor!, host))
        {
            return Responder(estado,
                new AccionAgente(TiposAccionAgente.PedirAyuda, Motivo: $"La pestaña ya no está en {datos.Plataforma}."), "Necesita ayuda");
        }

        var propuesta = await DecidirAsync(estado, lectura, anterior, datos, cancellationToken);
        if (propuesta.EsFallido)
            return Result.Fallo<PasoTareaAgente>(ModeloNoDisponible);

        var evaluacion = ReglasAgenteExtension.Evaluar(lectura, propuesta.Valor, datos);
        if (evaluacion.Accion is not { } accion)
        {
            var rechazos = estado.RechazosSeguidos + 1;
            estado = ConHistorial(estado with { RechazosSeguidos = rechazos }, $"propuesta rechazada: {evaluacion.Rechazo}");
            return rechazos > ReglasAgenteExtension.MaximoRechazosSeguidos
                ? Responder(estado, new AccionAgente(TiposAccionAgente.PedirAyuda, Motivo: "No encuentro cómo seguir en esta página. Continúa tú desde aquí."), "Necesita ayuda")
                : Responder(estado, new AccionAgente(TiposAccionAgente.Leer), "Volviendo a leer la página");
        }

        estado = ConHistorial(
            estado with { RechazosSeguidos = 0, Confirmacion = evaluacion.Pendiente, AdjuntoEnCurso = accion.AcreditacionId },
            Anotar(accion, propuesta.Valor));
        return Responder(estado, accion, Progreso(accion, datos));
    }

    public async Task<Result<PasoTareaAgente>> ConfirmarAsync(
        EstadoTareaAgente estado, Guid confirmacionId, bool aceptada, CancellationToken cancellationToken = default)
    {
        if (estado.Confirmacion is not { } pendiente || pendiente.Id != confirmacionId)
            return Result.Fallo<PasoTareaAgente>(EstadoInvalido);

        estado = estado with { Confirmacion = null };
        if (!aceptada)
        {
            return Responder(ConHistorial(estado, "confirmación rechazada por la persona"),
                new AccionAgente(TiposAccionAgente.Terminar, Motivo: "Has rechazado la confirmación. No se ha enviado nada."), "Tarea terminada");
        }

        var proveedor = await ObtenerProveedorAsync(estado, cancellationToken);
        var datos = proveedor is null ? null : await CargarDatosAsync(estado, proveedor, cancellationToken);
        if (datos is null)
            return Result.Fallo<PasoTareaAgente>(NoEncontrada);

        // Regla 2, otra vez, contra la ficha de ahora. Que el formulario siga siendo el mismo lo comprueba la extensión con la huella.
        if (!ReglasAgenteExtension.SoloContieneAlTrabajador(pendiente.DocumentosIdentidad, datos.Dni))
        {
            return Responder(estado,
                new AccionAgente(TiposAccionAgente.PedirAyuda, Motivo: "El DNI del Trabajador ha cambiado desde que se preparó el envío. Revísalo antes de seguir."), "Necesita ayuda");
        }

        return Responder(ConHistorial(estado, $"confirmación de {pendiente.Clase} aceptada; pulsado {pendiente.Ref}"),
            new AccionAgente(TiposAccionAgente.Pulsar, pendiente.Ref, Huella: pendiente.Huella), "Enviando el formulario confirmado");
    }

    // Dos fallos seguidos, dentro de un paso o entre pasos (propuestas rechazadas), pasan la decisión al modelo de respaldo.
    private async Task<Result<PropuestaDecisorAgente>> DecidirAsync(
        EstadoTareaAgente estado, LecturaAgente lectura, ResultadoAnteriorAgente? anterior, DatosTareaAgente datos, CancellationToken cancellationToken)
    {
        var peticion = new PeticionDecisorAgente(
            ReglasAgenteExtension.DescribirObjetivo(datos),
            $"Paso {estado.Paso} de {ReglasAgenteExtension.TopePasos}. " + (estado.Historial.Count == 0 ? "Es el primero." : string.Join("; ", estado.Historial)),
            ReglasAgenteExtension.DescribirPagina(lectura, anterior, datos),
            UsarRespaldo: false,
            lectura, datos, AnteriorFallida: anterior is { Ok: false });

        for (var intento = estado.RechazosSeguidos; intento < IntentosConModeloHabitual; intento++)
        {
            var propuesta = await decisor.DecidirAsync(peticion, cancellationToken);
            if (propuesta.EsExitoso)
                return propuesta;
        }

        return await decisor.DecidirAsync(peticion with { UsarRespaldo = true }, cancellationToken);
    }

    private async Task<IReadOnlyList<ProveedorAcreditacionesDto>> ObtenerPendientesAsync(CancellationToken cancellationToken) =>
        await mediator.Send(new ObtenerAcreditacionesPorProveedorQuery(SoloSubiblesExtension: true, IncluirDominios: true), cancellationToken);

    private async Task<ProveedorAcreditacionesDto?> ObtenerProveedorAsync(EstadoTareaAgente estado, CancellationToken cancellationToken) =>
        (await ObtenerPendientesAsync(cancellationToken))
            .FirstOrDefault(p => p.ProveedorPlataformaCaeId == estado.ProveedorPlataformaCaeId && p.ProveedorActivo);

    // Null si ya no queda ninguna Acreditación de la tarea pendiente y en la cartera, o si la ficha del Trabajador no es visible.
    private async Task<DatosTareaAgente?> CargarDatosAsync(
        EstadoTareaAgente estado, ProveedorAcreditacionesDto proveedor, CancellationToken cancellationToken)
    {
        var vigentes = Documentos(proveedor)
            .Where(d => d.TrabajadorId == estado.TrabajadorId && d.CentroId == estado.CentroId && estado.Acreditaciones.Contains(d.AcreditacionId))
            .DistinctBy(d => d.AcreditacionId)
            .ToDictionary(d => d.AcreditacionId);
        if (vigentes.Count == 0)
            return null;

        if (await mediator.Send(new ObtenerTrabajadorPorIdQuery(estado.TrabajadorId), cancellationToken) is not { } trabajador)
            return null;

        var empresa = trabajador.EmpresaId is { } empresaId
            ? await mediator.Send(new ObtenerEmpresaPorIdQuery(empresaId), cancellationToken)
            : null;
        var centro = vigentes.Values.Select(d => d.CentroNombre).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? string.Empty;

        var valores = new Dictionary<string, string>(StringComparer.Ordinal);
        void Ofrecer(string nombre, string? valor)
        {
            if (!string.IsNullOrWhiteSpace(valor))
                valores[nombre] = valor.Trim();
        }

        Ofrecer("dni", trabajador.Dni);
        Ofrecer("nombre", trabajador.Nombre);
        Ofrecer("apellidos", trabajador.Apellidos);
        Ofrecer("puesto", trabajador.Puesto);
        Ofrecer("empresa", trabajador.EmpleadorNombre);
        Ofrecer("cifEmpresa", empresa?.Cif);
        Ofrecer("centro", centro);
        Ofrecer("email", trabajador.Email);
        Ofrecer("telefono", trabajador.Telefono);

        // El alias sale de la posición en la tarea, no de lo que quede pendiente: «d2» es el mismo documento en todos los pasos.
        var documentos = estado.Acreditaciones
            .Select((id, indice) => (Id: id, Alias: $"d{indice + 1}"))
            .Where(d => vigentes.ContainsKey(d.Id))
            .Select(d => new DocumentoTareaAgente(d.Id, vigentes[d.Id].TipoDocumentoNombre, d.Alias, estado.Adjuntadas.Contains(d.Id)))
            .ToList();

        return new DatosTareaAgente(
            $"{trabajador.Nombre} {trabajador.Apellidos}".Trim(), trabajador.Dni, centro, proveedor.ProveedorNombre, valores, documentos);
    }

    // Los documentos de salud quedan fuera de la tarea del agente: ni se ofrecen, ni se adjuntan, ni se nombran al modelo.
    private static IEnumerable<AcreditacionDrillDownDto> Documentos(ProveedorAcreditacionesDto proveedor) =>
        proveedor.Clientes.SelectMany(c => c.Documentos).Where(d => !d.RevelaSalud);

    private static bool EsPortalDe(ProveedorAcreditacionesDto proveedor, string host) =>
        proveedor.ProveedorActivo
        && (proveedor.Dominios ?? []).Any(d => ResolucionProveedorPlataformaCaeService.CoincideHost(host, d));

    private static EstadoTareaAgente AnotarResultado(EstadoTareaAgente estado, ResultadoAnteriorAgente? anterior)
    {
        if (anterior is null)
            return estado;

        if (anterior.Ok && estado.AdjuntoEnCurso is { } adjunto && !estado.Adjuntadas.Contains(adjunto))
            estado = estado with { Adjuntadas = [.. estado.Adjuntadas, adjunto] };

        return anterior.Ok
            ? estado with { AdjuntoEnCurso = null }
            : ConHistorial(estado with { AdjuntoEnCurso = null }, "la acción anterior falló");
    }

    private static EstadoTareaAgente ConHistorial(EstadoTareaAgente estado, string anotacion) =>
        estado with { Historial = [.. estado.Historial.Append(anotacion).TakeLast(MaximoHistorial)] };

    // El historial vuelve al modelo en el paso siguiente: lleva nombres de datos y referencias, nunca valores ni texto de la página.
    private static string Anotar(AccionAgente accion, PropuestaDecisorAgente propuesta) => accion.Tipo switch
    {
        TiposAccionAgente.Rellenar => $"rellenar {propuesta.Dato} en {accion.Ref}",
        TiposAccionAgente.Adjuntar => $"adjuntar {propuesta.Documento} en {accion.Ref}",
        TiposAccionAgente.Elegir => $"elegir {accion.OpcionRef} en {accion.Ref}",
        TiposAccionAgente.Pulsar or TiposAccionAgente.PedirConfirmacion => $"{accion.Tipo} {accion.Ref}",
        _ => accion.Tipo,
    };

    private static string Progreso(AccionAgente accion, DatosTareaAgente datos) => accion.Tipo switch
    {
        TiposAccionAgente.Leer => "Leyendo la página",
        TiposAccionAgente.Pulsar => "Avanzando en el portal",
        TiposAccionAgente.Rellenar => "Rellenando los datos del Trabajador",
        TiposAccionAgente.Elegir => "Eligiendo una opción",
        TiposAccionAgente.IrA => "Abriendo otra página del portal",
        TiposAccionAgente.Adjuntar => $"Adjuntando «{datos.Documentos.First(d => d.AcreditacionId == accion.AcreditacionId).Nombre}»",
        TiposAccionAgente.PedirConfirmacion => "Esperando tu confirmación",
        TiposAccionAgente.Terminar => "Tarea terminada",
        _ => "Necesita ayuda",
    };

    private static Result<PasoTareaAgente> Responder(EstadoTareaAgente estado, AccionAgente accion, string progreso) =>
        Result.Exito(new PasoTareaAgente(estado, accion, new ProgresoAgente(estado.Paso, ReglasAgenteExtension.TopePasos, progreso)));
}