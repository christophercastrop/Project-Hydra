using System.Text.Json;
using CaeManager.Application.Centros;

namespace CaeManager.Application.Dashboard;

internal sealed record ActoAuditado(string Tipo, Guid Id, DateTime FechaUtc, bool Alta, string? Datos, Guid? UsuarioId = null);
internal sealed record ActoCentro(string Tipo, Guid Id, DateTime FechaUtc, Guid? Referencia = null, DateTime? Baja = null, Guid? UsuarioId = null);

/// <summary>
/// Usa las altas del interceptor de auditoría, incluso las de filas después anuladas o borradas.
/// Solo conserva identificadores e instantes. No importa la fecha prevista de la Visita o del trabajo.
/// </summary>
internal sealed class ActividadDeCentros
{
    private static readonly string[] Directos =
    [
        "Asignacion", "Visita", "Gestion", "Incidencia", "VerificacionExternaSubcontrata",
        "DocumentoGenerado", "SolicitudPrioridadDocumento", "RegistroAcceso", "SolicitudPermisoTrabajoCentro",
        "TrabajoProgramadoCentro", "SucesoPreventivoCentro", "DocumentoInformacionCentro",
    ];

    internal static readonly string[] Tipos =
    [
        .. Directos, "Centro", "Proyecto", "ProyectoTecnico", "Documento", "CanalGestionDocumental",
        "AcreditacionDocumentoPlataforma", "ReclamacionDocumental", "Mensaje",
    ];

    private readonly ILookup<Guid, ActoCentro> historial;
    private readonly ILookup<Guid, DateTime> actividad;
    private readonly ILookup<Guid, DateTime> dudas;
    private readonly CierresDeAltas cierres;

    internal ActividadDeCentros(IEnumerable<ActoCentro> actos, IReadOnlySet<Guid>? reclamacionesPorSmtp = null,
        CierresDeAltas? cierres = null)
    {
        this.cierres = cierres ?? new CierresDeAltas();
        var filas = actos.ToLookup(a => a.Tipo);
        historial = filas["Alta"].Concat(filas["Baja"]).Concat(filas["Restauracion"]).ToLookup(a => a.Id);
        var proyectos = Indice(filas["Proyecto"]);
        var canales = Indice(filas["CanalGestionDocumental"]);
        var acreditaciones = Indice(filas["CanalDeAcreditacion"].Concat(filas["GestionDeCanal"].Where(a => a.Referencia.HasValue)));
        var confirmados = new List<(Guid Centro, DateTime Fecha)>();
        var inciertos = new List<(Guid ClienteEmpresarialId, DateTime Fecha)>();

        void Anotar(Guid? centro, ActoCentro acto)
        {
            if (centro is { } id && id != Guid.Empty)
                confirmados.Add((id, acto.FechaUtc));
            else
                inciertos.Add((Guid.Empty, acto.FechaUtc));
        }

        foreach (var acto in filas["Directo"].Concat(filas["Prioridad"]))
            Anotar(acto.Referencia, acto);
        foreach (var acto in filas["EnProyecto"])
            Anotar(proyectos.GetValueOrDefault(acto.Referencia ?? Guid.Empty), acto);
        foreach (var acto in filas["GestionDeCanal"])
        {
            var canal = acto.Referencia ?? acreditaciones.GetValueOrDefault(acto.Id);
            Anotar(canales.GetValueOrDefault(canal), acto);
        }
        foreach (var acto in filas["Reclamacion"].Concat(filas["Incompleto"]))
            inciertos.Add((acto.Referencia ?? Guid.Empty, acto.FechaUtc));

        // Si el envío se registró pero falló su anotación, falta el Centro. Un paquete siempre tiene una Visita.
        SinCabecera("PrioridadValidacion", filas["Prioridad"]);
        // SMTP también deja una reclamación y mantiene la duda sobre su Cliente empresarial,
        // pero nunca genera la salida de Mensaje que se contrasta aquí.
        SinCabecera("ReclamacionEnviada", filas["Reclamacion"].Where(a => reclamacionesPorSmtp?.Contains(a.Id) != true));
        actividad = confirmados.ToLookup(p => p.Centro, p => p.Fecha);
        dudas = inciertos.ToLookup(p => p.ClienteEmpresarialId, p => p.Fecha);

        void SinCabecera(string origen, IEnumerable<ActoCentro> cabeceras)
        {
            // El rastro de salida se escribe antes del envío. No prueba por sí solo que el correo saliera.
            // Una anotación de otro usuario o de otro mes no resuelve la duda.
            var anotaciones = cabeceras.ToLookup(a => (a.UsuarioId, Mes: CorteDeMesDeNegocio.MesDe(a.FechaUtc)));
            foreach (var grupo in filas[origen].GroupBy(a => (a.UsuarioId, Mes: CorteDeMesDeNegocio.MesDe(a.FechaUtc))))
            {
                var envios = grupo.OrderBy(a => a.FechaUtc).ToArray();
                var confirmaciones = anotaciones[grupo.Key].OrderBy(a => a.FechaUtc).ToArray();
                var justificadas = 0;
                if (confirmaciones.Length <= envios.Length
                    && envios.Zip(confirmaciones).All(p => p.First.FechaUtc <= p.Second.FechaUtc))
                {
                    // Si las primeras n anotaciones preceden a la salida n+1, solo pueden
                    // justificar las primeras n salidas. Un fallo posterior no las invalida.
                    // Con empate o solapamiento, mantener la duda hasta que cuadre el grupo.
                    for (var n = 1; n <= confirmaciones.Length; n++)
                        if (n == envios.Length || confirmaciones[n - 1].FechaUtc < envios[n].FechaUtc)
                            justificadas = n;
                }

                foreach (var envio in envios.Skip(justificadas))
                    inciertos.Add((Guid.Empty, envio.FechaUtc));
            }
        }
    }

    private static Dictionary<Guid, Guid> Indice(IEnumerable<ActoCentro> filas) =>
        filas.GroupBy(a => a.Id).ToDictionary(g => g.Key, g => g.First().Referencia ?? Guid.Empty);

    internal DateTime? AltaDelMes(CentroMedido centro, DateTime inicio, DateTime fin, DateTime corte)
    {
        var creacion = centro.Vida.CreadoEnUtc;
        if (creacion < CorteDeMesDeNegocio.InicioAltasConActividadUtc || creacion >= fin || creacion > corte)
            return null;
        if (cierres.PrimerCobro(centro.Id) < inicio)
            return null;
        if (creacion >= inicio)
            return creacion;
        if (!historial.Contains(centro.Id))
            return null;

        // En cada mes solo abre una oportunidad de cobro la primera restauración. Si vuelve
        // a causar baja, se evalúa toda la actividad del mes desde esa primera restauración.
        var restauraciones = historial[centro.Id].Where(a => a.Tipo == "Restauracion"
            && a.FechaUtc > creacion && a.FechaUtc <= corte && a.FechaUtc < fin).Select(a => a.FechaUtc);
        var delMes = restauraciones.Where(f => f >= inicio).Min(f => (DateTime?)f);
        if (delMes is null)
            return null;

        foreach (var grupo in restauraciones.Where(f => f < inicio).Prepend(creacion).GroupBy(CorteDeMesDeNegocio.MesDe))
        {
            var (anyo, mes) = grupo.Key;
            var alta = grupo.Min();
            var finAnterior = CorteDeMesDeNegocio.FinEnUtc(anyo, mes);
            var exenta = cierres.Cerrado(anyo, mes)
                ? cierres.Exenta(centro, alta)
                : Motivo(centro, finAnterior, finAnterior, alta) == MotivoAltaCentro.SinActividad;
            if (!exenta)
                return null;
        }
        return delMes;
    }

    internal MotivoAltaCentro Motivo(CentroMedido centro, DateTime corte, DateTime fin, DateTime? inicioAlta = null)
    {
        // El cobro de una restauración posterior acredita la exención de las altas previas.
        // Conservarla incluso si llega actividad tardía. Al recerrar el mes del cobro se
        // necesitará esa línea para distinguir una exención de una foto sin desglose.
        if (cierres.PrimerCobro(centro.Id) >= fin)
            return MotivoAltaCentro.SinActividad;

        var alta = inicioAlta ?? centro.Vida.CreadoEnUtc;
        var historia = historial[centro.Id];
        // La baja rige al marcar la ficha, aunque el lote termine de guardarse después del corte.
        // El orden del historial sigue siendo el de los guardados, incluidas las restauraciones.
        var ultimo = historia.Where(a => (a.Baja ?? a.FechaUtc) <= corte && (a.Baja ?? a.FechaUtc) < fin)
            .MaxBy(a => a.FechaUtc);
        // Restaurar borra la baja en la ficha. Para un corte anterior a la restauración manda el historial.
        var bajaActual = centro.Vida.EliminadoEnUtc;
        var baja = bajaActual <= corte && bajaActual < fin ? bajaActual : ultimo?.Baja ?? bajaActual;
        if (baja is null)
            return centro.Vida.EstaEliminado ? MotivoAltaCentro.ActividadDesconocida : MotivoAltaCentro.Ordinaria;
        if (baja >= fin || baja > corte)
            return MotivoAltaCentro.Ordinaria;

        bool EnVida(DateTime fecha) => fecha >= alta && fecha <= baja;
        if (actividad[centro.Id].Any(EnVida))
            return MotivoAltaCentro.ConActividad;

        // Para eximir hacen falta ambos extremos del historial. Una purga o un hueco no demuestra inactividad.
        // PostgreSQL conserva microsegundos. El JSON de auditoría también puede tener la séptima cifra.
        if (baja < alta || ultimo?.Baja is not { } registrada || registrada.Ticks / 10 != baja.Value.Ticks / 10
            || !historia.Any(a => a.FechaUtc <= ultimo.FechaUtc && (alta == centro.Vida.CreadoEnUtc
                ? a.Tipo == "Alta" : a.Tipo == "Restauracion" && a.FechaUtc == alta))
            || dudas[Guid.Empty].Any(EnVida) || dudas[centro.ClienteEmpresarialId].Any(EnVida))
            return MotivoAltaCentro.ActividadDesconocida;

        return MotivoAltaCentro.SinActividad;
    }

    internal static ActoCentro Extraer(ActoAuditado fila)
    {
        ActoCentro Acto(string tipo, Guid? referencia = null, DateTime? baja = null) =>
            new(tipo, fila.Id, fila.FechaUtc, referencia, baja, fila.UsuarioId);

        if (fila.Datos is null)
            return Acto("Incompleto");

        try
        {
            using var json = JsonDocument.Parse(fila.Datos);
            var datos = json.RootElement;
            if (datos.ValueKind != JsonValueKind.Object)
                return Acto("Incompleto");

            Guid? Id(string campo) => datos.TryGetProperty(campo, out var valor)
                && valor.ValueKind == JsonValueKind.String && valor.TryGetGuid(out var id) ? id : null;

            bool NoEsInicial(string campo) => datos.TryGetProperty(campo, out var valor)
                && valor.ValueKind == JsonValueKind.Number && valor.TryGetInt32(out var numero) && numero != 0;

            if (Directos.Contains(fila.Tipo))
            {
                if (fila.Tipo == "DocumentoGenerado" && datos.TryGetProperty("CentroId", out var centro)
                    && centro.ValueKind == JsonValueKind.Null)
                    return Acto("Ignorar");
                return Acto(fila.Tipo == "SolicitudPrioridadDocumento" ? "Prioridad" : "Directo", Id("CentroId"));
            }

            switch (fila.Tipo)
            {
                case "Centro":
                    if (datos.TryGetProperty("EliminadoEnUtc", out var fecha) && fecha.ValueKind == JsonValueKind.String)
                        return fecha.TryGetDateTime(out var baja) ? Acto("Baja", baja: baja) : Acto("Incompleto");
                    if (fila.Alta)
                        return Acto("Alta");
                    if (datos.TryGetProperty("EstaEliminado", out var eliminado) && eliminado.ValueKind == JsonValueKind.False)
                        return Acto("Restauracion");
                    break;
                case "Proyecto":
                case "CanalGestionDocumental":
                    return Acto(fila.Tipo, Id("CentroId"));
                case "ProyectoTecnico":
                    return Acto("EnProyecto", Id("ProyectoId"));
                case "Documento":
                    if (Id("ProyectoId") is { } proyecto)
                        return Acto("EnProyecto", proyecto);
                    if (fila.Alta && (!datos.TryGetProperty("ProyectoId", out var destino) || destino.ValueKind != JsonValueKind.Null))
                        return Acto("Incompleto");
                    break;
                case "AcreditacionDocumentoPlataforma":
                    var canal = Id("CanalGestionDocumentalId");
                    // La fila automática nace pendiente y sin vigencia confirmada. Una confirmación manual
                    // de vigencia también es gestión aunque no haya cambiado el estado de subida.
                    if (NoEsInicial("Estado") || NoEsInicial("EstadoVigencia") || Id("UltimoCambioEstadoAManoId") is not null)
                        return Acto("GestionDeCanal", canal);
                    if (fila.Alta && !datos.TryGetProperty("Estado", out _))
                        return Acto("Incompleto");
                    if (fila.Alta)
                        return Acto("CanalDeAcreditacion", canal);
                    break;
                case "ReclamacionDocumental":
                    if (Id("CentroId") is { } acreditado)
                        return Acto("Directo", acreditado);
                    if (Id("ClienteId") is { } cliente)
                        return Acto("Reclamacion", cliente);
                    return Acto("Reclamacion");
                case "Mensaje":
                    if (!datos.TryGetProperty("criterios", out var criterios) || criterios.ValueKind != JsonValueKind.Object
                        || !criterios.TryGetProperty("origen", out var origen) || origen.ValueKind != JsonValueKind.String)
                        return Acto("Incompleto");
                    return origen.GetString() switch
                    {
                        "PrioridadValidacion" => Acto("PrioridadValidacion"),
                        "Reclamacion" => Acto("ReclamacionEnviada"),
                        _ => Acto("Ignorar"),
                    };
            }

            return Acto("Ignorar");
        }
        catch (JsonException)
        {
            return Acto("Incompleto");
        }
    }
}
