using System.Linq.Expressions;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;

namespace CaeManager.Domain.Inbound.ContratosAcceso;

/// <summary>
/// Contrato de acceso (Inbound M1): la relación Empresas contratistas × Centro de trabajo × periodo que da a esas
/// Empresas contratistas acceso al Centro. Vive en el Tenant propietario del Cliente empresarial —el titular del
/// Centro—, no en el de ninguna Empresa contratista: cada Empresa contratista es la Empresa contraparte local con la que
/// ese Tenant la representa (modelo egocéntrico por Tenant), nunca el Tenant de la contratista. Desde IN-44 un contrato
/// tiene una o varias Empresas contratistas, una <see cref="ParticipacionContratoAcceso"/> por cada una
/// (<see cref="Participaciones"/>). <see cref="EmpresaContratistaId"/> es la de la primera participación y sigue ahí por
/// compatibilidad hasta que los lectores pasen por las participaciones.
///
/// <para>
/// <b>Los requisitos no se guardan aquí.</b> Lo que se exige a la Empresa contratista mientras el contrato está
/// vigente son los requisitos activos de las <see cref="Requisitos.PlantillaRequisitos"/> que le aplican (por Actividad,
/// por riesgo, del Centro o exigencia del Cliente empresarial: CA-1, capas que se resuelven al leer con
/// <see cref="Requisitos.ResolucionRequisitosPorCapas"/>, B-15: las del Centro, las exigencias de su Cliente
/// empresarial, las de sus Actividades y las de sus riesgos Validados, con los «No aplica», las equivalencias y los ajustes
/// del contrato): un contrato no copia ni congela requisitos, y cambiar una
/// plantilla cambia lo que se pide a todos los contratos vigentes a los que alcanza. Las filas <c>TipoDocumentoCentro</c>
/// (opción 1 de DI-04) eran el modelo anterior para el contrato de acceso y ningún código de Inbound lee ya sus filas; siguen
/// vivas como documentación requerida del Centro fuera de Inbound.
/// </para>
///
/// <para>
/// <b>Nombre.</b> <see cref="Nombre"/> es opcional y distingue dos contratos de la misma Empresa contratista en el mismo
/// Centro: el alta lo exige cuando ya hay otro en vigor (Chris, 2026-12-24).
/// </para>
///
/// <para>
/// <b>Contrato general del Centro (Chris, 2026-12-23).</b> Un Centro puede tener un contrato general al que se van asignando
/// Empresas contratistas. Cada una lleva su propia fila de contrato y todas comparten <see cref="ContratoGeneralId"/>: así su
/// vínculo con el Tenant TEC, su autorización de lectura, sus asignaciones, sus Actividades y sus ajustes de requisitos
/// siguen siendo suyos, por las mismas fronteras que en un contrato propio. Lo que es del contrato general (nombre, fin
/// contratado y condiciones) es igual en todas: <see cref="CrearEnGeneral"/> lo copia al asignar y
/// <see cref="AdoptarTerminosDelGeneral"/> lo propaga al cambiarlo. Las fechas de cada fila delimitan el acceso de esa Empresa
/// contratista y pueden ser más cortas que la vigencia común. La base impide dos contratos generales distintos en
/// periodos que se solapan en un Centro y a la misma Empresa contratista dos veces en el mismo.
/// </para>
///
/// <para>
/// <see cref="ClienteEmpresarialId"/> es la Empresa titular del Centro y tiene que coincidir con <c>Centro.ClienteId</c>: la
/// FK compuesta (TenantId, CentroId, ClienteEmpresarialId) contra la clave alternativa (TenantId, Id, ClienteId) de Centro lo hace irrepresentable en la
/// base, igual que en <see cref="Proyectos.Proyecto"/>. Que ninguna Empresa contratista sea el propio Cliente
/// empresarial es invariante de dominio (<see cref="Crear"/> y <see cref="AnadirParticipacion"/>). Se llama <c>ClienteEmpresarialId</c> y no
/// <c>ClienteId</c> como las tablas nuevas de Plataforma CAE y de tolerancias por Cliente empresarial:
/// <c>ClienteIdNoSeExtiendeTests</c> congela la columna legacy <c>ClienteId</c> mientras la decisión D1 siga abierta.
/// </para>
///
/// <para>
/// <b>Estado (B-05).</b> El ciclo de vida es <see cref="EstadoContratoAcceso"/>, con sus transiciones aquí. Finalizar
/// (desde Activo, o desde Suspendido ya empezado, que conserva la columna en Suspendido: <see cref="Finalizar"/>)
/// guarda además <see cref="FechaCierreReal"/>, el cierre real, que puede adelantarse a <see cref="FechaFin"/> (el fin
/// contratado; null = indefinido). Un contrato Finalizado no se reabre: D-21 (DECISION_LOG 2026-11-14) retira
/// <c>Reabrir</c>. El criterio de vigencia en un día vive en <see cref="EstaVigenteEn"/>, el mismo que traducen a SQL las
/// consultas y que repite la auxiliar <c>app_inbound_tenant_contratista_del_contrato</c> de la lectura entre Tenants, que
/// desde IN-44, parte 2b3, exige además una participación vigente. Las
/// guardas y lo que se muestra usan <see cref="EstadoEfectivo"/>, que trata como Finalizado el contrato que cerró la
/// versión anterior durante el relevo y el Suspendido finalizado, que conserva la columna en Suspendido. Renovar, Cancelar, Finalizar y Fijar condiciones dejan su acción de negocio en la
/// fila de auditoría (<see cref="IAccionAuditoriaPropia"/>, plan backend Inbound § 7).
/// </para>
///
/// <para>
/// <b>Solapes permitidos.</b> Dos contratos de la misma Empresa contratista en el mismo Centro pueden solaparse en el
/// tiempo: no hay regla de unicidad ni índice único. D-20 (DECISION_LOG 2026-11-14) lo fija así para DN-6: los contratos
/// solapados no se prohíben, como en Proyecto (varios Proyectos abiertos en un Centro).
/// </para>
/// </summary>
public class ContratoAcceso : EntidadBase, IAccionAuditoriaPropia, IPropiedadesSensiblesAuditoria
{
    public const int LongitudMaximaNotas = 1000;

    /// <summary>Longitud máxima de <see cref="Nombre"/>.</summary>
    public const int LongitudMaximaNombre = 120;

    /// <summary>Longitud del código ISO 3166-1 alfa-2 de <see cref="PaisEmpresaContratista"/>.</summary>
    public const int LongitudPais = 2;

    /// <summary>Longitud máxima de <see cref="ContactoNombre"/>.</summary>
    public const int LongitudMaximaContactoNombre = 200;

    /// <summary>Longitud máxima de <see cref="ContactoCorreo"/>: la de un correo de la ficha de Empresa (RFC 5321).</summary>
    public const int LongitudMaximaContactoCorreo = 254;

    // El contacto de la Empresa contratista contiene datos personales y las notas tienen visibilidad restringida.
    // La auditoría conserva qué cambió, quién y cuándo, nunca el valor.
    IReadOnlyCollection<string> IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria =>
        [nameof(ContactoNombre), nameof(ContactoCorreo), nameof(Notas), nameof(HuellaAlta)];

    private readonly List<HistorialVigenciaContrato> _historialVigencia = [];
    private readonly List<ParticipacionContratoAcceso> _participaciones = [];

    public Guid ClienteEmpresarialId { get; private set; }

    // Identidad de la solicitud original, independiente de las ediciones posteriores.
    public Guid? OperacionAltaId { get; private set; }
    public int? PosicionAlta { get; private set; }
    public string? HuellaAlta { get; private set; }

    public void IdentificarAlta(Guid operacion, int posicion, string huella)
    {
        if (OperacionAltaId is not null || operacion == Guid.Empty || posicion < 0 || huella.Length != 64)
            throw new InvalidOperationException("Identificación de alta no válida.");
        OperacionAltaId = operacion;
        PosicionAlta = posicion;
        HuellaAlta = huella;
    }
    public Guid CentroId { get; private set; }

    /// <summary>Orden asignado por la base al dar de alta en el Tenant TCE. Las altas anteriores al versionado comparten el cero.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public long OrdenAltaRequisitos { get; private set; }

    /// <summary>
    /// La Empresa contratista con la que se dio de alta el contrato, que es la de su primera participación
    /// (<see cref="Participaciones"/>). No cambia aunque esa participación se retire. Desde la parte 2a de IN-44,
    /// <c>AlcanceEmpresasContratistas</c> y el filtro por Empresa contratista de <c>ObtenerContratosAccesoQuery</c> leen las
    /// participaciones, y desde la parte 2c1 la aptitud y la comprobación de credencial citan la Empresa contratista de la
    /// participación vigente. La cola de validación Inbound también resuelve la Empresa contratista por Participación
    /// vigente del Tenant TEC autorizado. Otros lectores de Application aún usan esta columna.
    /// </summary>
    // shortcut: columna de compatibilidad hasta la parte 2 de IN-44, se retira cuando todos los lectores pasen por la participación
    public Guid EmpresaContratistaId { get; private set; }
    public DateOnly FechaInicio { get; private set; }
    public DateOnly? FechaFin { get; private set; }

    // Solo se guarda el intervalo común aparte si esta fila tiene fechas pactadas propias.
    public DateOnly? InicioGeneralSiAcotado { get; private set; }
    public DateOnly? FinGeneralSiAcotado { get; private set; }
    public DateOnly InicioComun => InicioGeneralSiAcotado ?? FechaInicio;
    public DateOnly? FinComun => InicioGeneralSiAcotado is null ? FechaFin : FinGeneralSiAcotado;
    public DateOnly? FechaCierreReal { get; private set; }
    public string? Notas { get; private set; }

    /// <summary>Nombre del contrato, recortado; null si no tiene. En un contrato general es el mismo en todas sus filas.</summary>
    public string? Nombre { get; private set; }

    /// <summary>
    /// Identifica el contrato general del Centro al que pertenece esta fila; null en un contrato propio. Lo comparten las
    /// filas de todas sus Empresas contratistas y es el <c>Id</c> de la primera, que puede finalizar sin que el contrato
    /// general acabe para las demás. No cambia después del alta.
    /// </summary>
    public Guid? ContratoGeneralId { get; private set; }

    public bool EsGeneral => ContratoGeneralId is not null;

    public EstadoContratoAcceso Estado { get; private set; }
    public TipoContratoAcceso? Tipo { get; private set; }
    public PropiaActividadContrato? PropiaActividad { get; private set; }
    public int? NivelMaxSubcontrata { get; private set; }
    public int? CupoTrabajadores { get; private set; }
    public int? CupoSubcontratas { get; private set; }
    public string? MotivoCupo { get; private set; }

    /// <summary>Máximo de Trabajadores asignados de cada Empresa subcontratista; null es sin límite.</summary>
    public int? CupoTrabajadoresSubcontratista { get; private set; }

    /// <summary>
    /// País de la Empresa contratista en este contrato: código ISO 3166-1 alfa-2 en mayúsculas, o nulo si no se conoce. Es lo
    /// que leerá <c>RequisitoPlantilla.SePideA</c> (Nacionales o Extranjeros) en los requisitos de Empresa contratista
    /// (decisión del 2026-11-14): España es nacional y cualquier otro, extranjero. Con nulo se pide todo, nacionales y extranjeros
    /// (falla cerrado, decisión del 2026-12-03; <see cref="Requisitos.ResolucionRequisitosPorCapas"/>). Vive en el
    /// contrato y no en la Empresa contraparte. La base repite el formato con un CHECK. Ver
    /// <see cref="FijarPaisEmpresaContratista"/>.
    /// </summary>
    public string? PaisEmpresaContratista { get; private set; }

    /// <summary>
    /// Nombre de la persona de contacto de la Empresa contratista en el alta de este contrato (B-06; DECISION_LOG 2026-11-13,
    /// «el contacto de la Empresa contratista es obligatorio en el alta»). Va siempre con <see cref="ContactoCorreo"/>: los dos o
    /// ninguno, y la base lo repite con un CHECK. Obligatorio en las altas nuevas (lo exige <c>CrearContratoAccesoCommand</c>);
    /// nulo en los contratos dados de alta antes de esta columna. Vive en el contrato y no en la Empresa contraparte (decisión
    /// de B-08). Es un dato personal de un tercero: no llega en claro al historial de auditoría
    /// (<see cref="IPropiedadesSensiblesAuditoria"/>). Ver <see cref="EstablecerContacto"/>.
    /// </summary>
    public string? ContactoNombre { get; private set; }

    /// <summary>
    /// Correo de la persona de contacto de la Empresa contratista en el alta (ver <see cref="ContactoNombre"/>). Si ninguna
    /// organización de TALVEG tiene el CIF de la Empresa contratista, es a quien se invita a darse de alta (B-08).
    /// </summary>
    public string? ContactoCorreo { get; private set; }

    /// <summary>
    /// El Tenant de la Empresa contratista (Inbound M1, PR 2): el otro extremo del contrato, donde viven los Documentos
    /// originales de la Empresa contratista y donde ella concede su <c>AutorizacionLecturaDocumental</c> para este
    /// contrato. Null mientras no se haya vinculado. No es <see cref="EmpresaContratistaId"/>: aquel es la Empresa
    /// contraparte local de este Tenant; este es otro Tenant, y no hay FK posible hacia él. Ver
    /// <see cref="VincularTenantContratista"/>.
    /// </summary>
    public Guid? TenantContratistaId { get; private set; }

    /// <summary>
    /// Los cambios del fin contratado, solo inserción (<see cref="HistorialVigenciaContrato"/>). No lo carga
    /// <c>ObtenerPorIdAsync</c>: aquí solo se añaden filas nuevas, que EF inserta al guardar.
    /// </summary>
    public IReadOnlyList<HistorialVigenciaContrato> HistorialVigencia => _historialVigencia.AsReadOnly();

    /// <summary>
    /// Las participaciones de las Empresas contratistas, activas, retiradas y anuladas (IN-44). El alta del contrato
    /// crea la primera. Antes de añadir, retirar o anular una participación, los comandos releen el contrato y sus
    /// participaciones con <c>ReleerConParticipacionesPorIdAsync</c> para comprobar la versión y las invariantes
    /// con los datos actuales.
    /// </summary>
    public IReadOnlyList<ParticipacionContratoAcceso> Participaciones => _participaciones.AsReadOnly();

    /// <summary>Sin cierre real y en un estado no final (pendiente de confirmar, activo o suspendido).</summary>
    public bool EstaAbierto =>
        FechaCierreReal is null
        && Estado is EstadoContratoAcceso.PendienteDeConfirmar or EstadoContratoAcceso.Activo or EstadoContratoAcceso.Suspendido;

    /// <summary>
    /// El estado que vale para las transiciones y que se muestra: <see cref="Estado"/>, salvo un contrato Activo o
    /// Suspendido con <see cref="FechaCierreReal"/>, que es Finalizado. El Activo con cierre real solo lo produce el
    /// <c>Cerrar</c> de la versión anterior a B-05 durante el relevo azul/verde, que no conoce la columna <c>Estado</c>; su
    /// periodo de lectura documental es el mismo de un Finalizado (<see cref="VigenteEn"/>). El Suspendido con cierre real lo
    /// produce, además de esa versión, <see cref="Finalizar"/> sobre un Suspendido ya empezado (DECISION_LOG 2026-12-06), y
    /// es su forma definitiva, no un resto del relevo: <see cref="VigenteEn"/> sigue sin darle acceso ningún día (falla
    /// cerrado) aunque se muestre Finalizado, y la base no deja pasarlo a Finalizado
    /// (<c>TR_ContratosAcceso_CierreIrreversible</c> solo admite Activo → Finalizado con cierre real). La misma versión
    /// anterior puede escribir un cierre real en un Pendiente de confirmar, un Cancelado o un Rechazado, que ella ve
    /// abiertos: conservan su estado, no dan acceso y no admiten ninguna transición (<see cref="ExigirEstado"/>). La columna
    /// no se corrige al leer. La migración de normalización posterior al relevo solo puede pasar a Finalizado los Activos
    /// con cierre real; ningún lector SQL filtra por <c>Estado = 'Finalizado'</c>, y quien enseñe el estado de la columna
    /// tiene que traducirlo con el cierre real, como hace esta propiedad.
    /// </summary>
    public EstadoContratoAcceso EstadoEfectivo =>
        FechaCierreReal is not null && Estado is EstadoContratoAcceso.Activo or EstadoContratoAcceso.Suspendido
            ? EstadoContratoAcceso.Finalizado
            : Estado;

    public CondicionesContratoAcceso Condiciones =>
        new(Tipo, PropiaActividad, NivelMaxSubcontrata, CupoTrabajadores, CupoSubcontratas, MotivoCupo, CupoTrabajadoresSubcontratista);

    private ContratoAcceso()
    {
    }

    /// <param name="pendienteDeConfirmar">
    /// El alta nace <see cref="EstadoContratoAcceso.PendienteDeConfirmar"/> cuando el Tenant TEC aún no confirmó a este
    /// Tenant TCE, y <see cref="EstadoContratoAcceso.Activo"/> si ya lo hizo (plan backend Inbound § 2.2). Quién lo sabe
    /// es la confirmación por Tenant TCE (B-09). La respuesta explícita «No lo sé» siempre deja el contrato pendiente.
    /// Aclararla permite la confirmación posterior, sin suplir la autoridad del Tenant TEC.
    /// </param>
    /// <param name="periodo">Fechas propias de la Empresa contratista dentro del contrato general.</param>
    public static ContratoAcceso Crear(
        Guid clienteEmpresarialId, Guid centroId, Guid empresaContratistaId, DateOnly fechaInicio, DateOnly? fechaFin, string? notas,
        CondicionesContratoAcceso? condiciones = null, bool pendienteDeConfirmar = false, string? nombre = null, bool general = false,
        PeriodoEnGeneral? periodo = null)
    {
        if (clienteEmpresarialId == Guid.Empty)
            throw new ArgumentException("El contrato de acceso debe pertenecer a un Cliente empresarial.", nameof(clienteEmpresarialId));
        if (centroId == Guid.Empty)
            throw new ArgumentException("El contrato de acceso debe pertenecer a un Centro de trabajo.", nameof(centroId));
        ParticipacionContratoAcceso.ExigirContratistaValida(empresaContratistaId, clienteEmpresarialId);
        ExigirFinNoAnteriorAlInicio(fechaInicio, fechaFin);

        if (periodo is not null && (!general || !periodo.CabeEn(fechaInicio, fechaFin)))
            throw new ArgumentException("La Participación debe quedar dentro del contrato general.", nameof(periodo));

        var contrato = new ContratoAcceso
        {
            ClienteEmpresarialId = clienteEmpresarialId,
            CentroId = centroId,
            EmpresaContratistaId = empresaContratistaId,
            FechaInicio = periodo?.Inicio ?? fechaInicio,
            FechaFin = periodo?.Fin ?? fechaFin,
            InicioGeneralSiAcotado = periodo is null ? null : fechaInicio,
            FinGeneralSiAcotado = periodo is null ? null : fechaFin,
            Estado = pendienteDeConfirmar || condiciones?.PropiaActividad == PropiaActividadContrato.NoLoSe
                ? EstadoContratoAcceso.PendienteDeConfirmar : EstadoContratoAcceso.Activo
        };
        contrato.EstablecerNotas(notas);
        contrato.Nombre = NormalizarNombre(nombre);
        if (general)
            contrato.ContratoGeneralId = contrato.Id;
        contrato.AplicarCondiciones(condiciones ?? CondicionesContratoAcceso.SinFijar);
        contrato._participaciones.Add(
            new ParticipacionContratoAcceso(contrato.Id, clienteEmpresarialId, empresaContratistaId, contrato.FechaInicio));
        return contrato;
    }

    /// <summary>
    /// Asigna otra Empresa contratista al contrato general de <paramref name="referencia"/>, una de sus filas abiertas: mismo
    /// Cliente empresarial, Centro, vigencia común, nombre y condiciones. Que no esté ya asignada lo comprueba el comando, que ve las
    /// demás filas, y lo repite la base.
    /// </summary>
    public static ContratoAcceso CrearEnGeneral(
        ContratoAcceso referencia, Guid empresaContratistaId, string? notas, bool pendienteDeConfirmar = false,
        PeriodoEnGeneral? periodo = null)
    {
        ArgumentNullException.ThrowIfNull(referencia);
        if (referencia.ContratoGeneralId is not { } generalId)
            throw new InvalidOperationException("Solo se asignan Empresas contratistas a un contrato general del Centro.");
        referencia.ExigirEstado("asignar otra Empresa contratista",
            EstadoContratoAcceso.PendienteDeConfirmar, EstadoContratoAcceso.Activo, EstadoContratoAcceso.Suspendido);
        if (referencia.EmpresaContratistaId == empresaContratistaId)
            throw new InvalidOperationException("La Empresa contratista ya está en este contrato general.");

        var contrato = Crear(referencia.ClienteEmpresarialId, referencia.CentroId, empresaContratistaId, referencia.InicioComun,
            referencia.FinComun, notas, referencia.Condiciones, pendienteDeConfirmar, referencia.Nombre, general: true, periodo: periodo);
        contrato.ContratoGeneralId = generalId;
        return contrato;
    }

    /// <summary>
    /// Iguala esta fila del contrato general con <paramref name="referencia"/>, la que se acaba de editar: nombre, fin
    /// contratado y condiciones. Vale en cualquier estado abierto, también suspendida o por confirmar, porque lo que cambia es
    /// el contrato general y no esta Empresa contratista; no cambia su estado. Devuelve false si ya coincidía.
    /// </summary>
    public bool AdoptarTerminosDelGeneral(
        ContratoAcceso referencia, OrigenCambioVigencia origen, Guid usuarioId, DateTime ahoraUtc)
    {
        ArgumentNullException.ThrowIfNull(referencia);
        if (referencia.Id == Id || ContratoGeneralId is null || referencia.ContratoGeneralId != ContratoGeneralId)
            throw new InvalidOperationException("Los dos contratos no son del mismo contrato general.");
        ExigirEstado("cambiar con su contrato general",
            EstadoContratoAcceso.PendienteDeConfirmar, EstadoContratoAcceso.Activo, EstadoContratoAcceso.Suspendido);

        ExigirRespuestaCompatible(referencia.Condiciones);
        var cambia = false;
        if (referencia.FinComun != FinComun)
        {
            ExigirParticipacionesDentroDe(referencia.FinComun);
            CambiarFin(referencia.FinComun, origen, usuarioId, ahoraUtc);
            if (origen == OrigenCambioVigencia.Renovacion)
                _accionAuditoria = RegistroAuditoria.AccionRenovado;
            cambia = true;
        }
        if (referencia.Condiciones != Condiciones)
        {
            ExigirCadenaValida(referencia.Condiciones);
            AplicarCondiciones(referencia.Condiciones);
            _accionAuditoria = RegistroAuditoria.AccionCondicionesFijadas;
            cambia = true;
        }
        if (referencia.Nombre != Nombre)
        {
            Nombre = referencia.Nombre;
            cambia = true;
        }
        return cambia;
    }

    /// <summary>
    /// Cambia el nombre del contrato, o lo quita con null. Solo en un contrato abierto. Devuelve false si es el que ya tiene.
    /// </summary>
    public bool Renombrar(string? nombre)
    {
        ExigirEstado("cambiar de nombre",
            EstadoContratoAcceso.PendienteDeConfirmar, EstadoContratoAcceso.Activo, EstadoContratoAcceso.Suspendido);
        var normalizado = NormalizarNombre(nombre);
        if (normalizado == Nombre)
            return false;
        Nombre = normalizado;
        return true;
    }

    private static string? NormalizarNombre(string? nombre)
    {
        if (string.IsNullOrWhiteSpace(nombre))
            return null;
        var recortado = nombre.Trim();
        if (recortado.Length > LongitudMaximaNombre)
            throw new ArgumentException($"El nombre del contrato no puede superar {LongitudMaximaNombre} caracteres.", nameof(nombre));
        return recortado;
    }

    /// <summary>
    /// Mete otra Empresa contratista en el contrato (IN-44) desde <paramref name="fechaAlta"/>. Solo en un contrato abierto
    /// (Pendiente de confirmar, Activo o Suspendido), igual que <see cref="Actualizar"/>. El alta no puede ser anterior al
    /// inicio ni posterior al fin contratado. La Empresa contratista no puede ser el Cliente empresarial, y tampoco una que ya
    /// tenga una participación activa en este contrato. Una Empresa contratista retirada sí puede volver con una participación
    /// nueva, a partir del día siguiente a su última retirada (DECISION_LOG 2026-11-25). Una anulada no cuenta ningún día
    /// y no limita la fecha de vuelta. Si hay una Participación anterior, se exige una decisión sobre sus requisitos.
    /// Renueva la Version del contrato para que dos cambios simultáneos de sus Empresas contratistas no se pisen.
    /// </summary>
    public ParticipacionContratoAcceso AnadirParticipacion(Guid empresaContratistaId, DateOnly fechaAlta,
        TratamientoRequisitosReingreso? tratamiento = null, Guid? usuarioId = null, DateTime? ahoraUtc = null,
        Guid? participacionPadreId = null)
    {
        ExigirEstado("ampliar con otra Empresa contratista",
            EstadoContratoAcceso.PendienteDeConfirmar, EstadoContratoAcceso.Activo, EstadoContratoAcceso.Suspendido);
        ParticipacionContratoAcceso.ExigirContratistaValida(empresaContratistaId, ClienteEmpresarialId);
        if (fechaAlta < FechaInicio)
            throw new ArgumentException("La Empresa contratista no puede entrar en el contrato antes de su inicio.", nameof(fechaAlta));
        if (FechaFin is { } fin && fechaAlta > fin)
            throw new ArgumentException("La Empresa contratista no puede entrar en el contrato después de su fin.", nameof(fechaAlta));
        var suyas = _participaciones.Where(p => p.EmpresaContratistaId == empresaContratistaId).ToList();
        if (suyas.Any(p => p.EstaActiva))
            throw new InvalidOperationException("La Empresa contratista ya participa en este contrato de acceso.");
        if (suyas.Any(p => p.Estado == EstadoParticipacionContrato.Retirada && p.FechaRetirada >= fechaAlta))
            throw new ArgumentException(
                "La Empresa contratista no puede volver al contrato antes del día siguiente a su última retirada.", nameof(fechaAlta));

        if (suyas.Any(p => !p.EstaEliminado))
        {
            if (tratamiento is null)
                throw new InvalidOperationException("Elige qué hacer con los requisitos de la Participación anterior.");
            if (!Enum.IsDefined(tratamiento.Value))
                throw new InvalidOperationException("La elección sobre los requisitos anteriores no es válida.");
            if (usuarioId is null || usuarioId == Guid.Empty || ahoraUtc is not { Kind: DateTimeKind.Utc })
                throw new InvalidOperationException("La reincorporación requiere el usuario y el momento de la elección en UTC.");
        }
        else if (tratamiento is not null)
            throw new InvalidOperationException("La Empresa contratista no tiene una Participación anterior en este contrato.");

        // Conservar mantiene el último corte de esta Empresa en este contrato, incluso tras varias reincorporaciones.
        var corteAnterior = tratamiento == TratamientoRequisitosReingreso.Conservar
            ? suyas.Where(p => !p.EstaEliminado && p.Estado != EstadoParticipacionContrato.Anulada && p.CorteRequisitosEnUtc.HasValue)
                .MaxBy(p => p.CorteRequisitosEnUtc)
            : null;
        var participacion = new ParticipacionContratoAcceso(Id, ClienteEmpresarialId, empresaContratistaId, fechaAlta,
            tratamiento, usuarioId, ahoraUtc, corteAnterior, participacionPadreId);
        if (participacionPadreId.HasValue)
            ExigirCadenaValida(Condiciones, participacion);
        // Lo mismo que hace la base al insertarla: la participación de la Empresa contratista del contrato lleva su Tenant TEC.
        if (empresaContratistaId == EmpresaContratistaId && TenantContratistaId is { } tenantContratista)
            participacion.ReflejarTenantContratista(tenantContratista);
        _participaciones.Add(participacion);
        RenovarVersion();
        return participacion;
    }

    /// <summary>
    /// Saca una Empresa contratista del contrato desde <paramref name="fechaRetirada"/>, el primer día que ya no cuenta: el
    /// último día que cuenta es el anterior (IN-44, DECISION_LOG 2026-11-25 y D3 del 2026-12-02, ver
    /// <see cref="ParticipacionContratoAcceso.VigenteEn"/>). Solo una participación ya empezada (alta hoy o antes): la que aún no ha empezado se anula
    /// con <see cref="AnularParticipacion"/>. La participación queda Retirada en el acto, con su historial, así que la
    /// retirada no se programa: su fecha es hoy o anterior, no antes del alta, y no pasa del fin contratado. Solo en un
    /// contrato abierto, como <see cref="AnadirParticipacion"/>. Renueva la Version del contrato, como el alta.
    ///
    /// <para>
    /// Además, la retirada no deja ningún día del contrato sin Empresa contratista: otra participación activa tiene que
    /// estar ya en el contrato el propio día de <paramref name="fechaRetirada"/> (su alta, como muy tarde, ese día), porque
    /// ese día la retirada ya no cuenta (D3: aptitud, portería y lectura entre Tenants). Es la interpretación de «no se
    /// retira la última participación activa» (DECISION_LOG 2026-11-25) que fijó la subcoordinadora de Inbound tras la
    /// revisión adversarial de la parte 1 de IN-44: una participación futura no cuenta como otra activa para la retirada si
    /// entra más tarde, porque retirar la actual dejaría el contrato sin nadie hasta entonces y la futura quedaría atrapada
    /// (no se anula por ser la última activa, ni se retira por no haber empezado). La anulación sigue contando cualquier otra
    /// activa (<see cref="AnularParticipacion"/>).
    /// </para>
    /// </summary>
    public void RetirarParticipacion(Guid empresaContratistaId, DateOnly fechaRetirada, Guid usuarioId, DateTime ahoraUtc) =>
        RetirarParticipacionActiva(ParticipacionQueSale("retirar una Empresa contratista", p => p.EmpresaContratistaId == empresaContratistaId),
            fechaRetirada, usuarioId, ahoraUtc);

    /// <summary>
    /// Retira esta participación concreta. Una fecha anterior al alta solicita su anulación, con las guardas de
    /// <see cref="AnularParticipacion"/>. Referenciar una participación histórica nunca actúa sobre un reingreso posterior.
    /// </summary>
    public void RetirarParticipacionPorId(Guid participacionId, DateOnly fechaRetirada, Guid usuarioId, DateTime ahoraUtc)
    {
        var participacion = ParticipacionQueSale("retirar una Empresa contratista", p => p.Id == participacionId);
        if (fechaRetirada < participacion.FechaAlta && participacion.FechaAlta > DiaDeNegocio.De(ahoraUtc))
            AnularParticipacionActiva(participacion, usuarioId, ahoraUtc);
        else
            RetirarParticipacionActiva(participacion, fechaRetirada, usuarioId, ahoraUtc);
    }

    private void RetirarParticipacionActiva(ParticipacionContratoAcceso participacion, DateOnly fechaRetirada, Guid usuarioId, DateTime ahoraUtc)
    {
        if (participacion.FechaAlta > DiaDeNegocio.De(ahoraUtc))
            throw new InvalidOperationException(
                "La Empresa contratista aún no ha empezado en el contrato de acceso: su participación se anula, no se retira.");
        if (fechaRetirada > DiaDeNegocio.De(ahoraUtc))
            throw new ArgumentException("La retirada de una Empresa contratista no puede ser posterior a hoy.", nameof(fechaRetirada));
        if (FechaFin is { } fin && fechaRetirada > fin)
            throw new ArgumentException("La retirada no puede ser posterior al fin contratado.", nameof(fechaRetirada));
        participacion.ExigirRetirable(fechaRetirada, usuarioId);
        if (_participaciones.Any(p => p.ParticipacionPadreId == participacion.Id
            && p.Estado == EstadoParticipacionContrato.Retirada && p.FechaRetirada > fechaRetirada))
            throw new InvalidOperationException("La retirada no puede preceder a la de una Empresa subcontratada.");
        // D3: el día de fechaRetirada la retirada ya no cuenta, así que otra tiene que estar vigente ese mismo día.
        if (!_participaciones.Any(p => p != participacion && p.EstaActiva && p.FechaAlta <= fechaRetirada))
            throw new InvalidOperationException(
                "La retirada dejaría el contrato de acceso sin Empresa contratista algún día: otra tiene que estar en el contrato, "
                + "como muy tarde, el propio día de la retirada.");

        participacion.Retirar(fechaRetirada, usuarioId, ahoraUtc);
        RenovarVersion();
    }

    /// <summary>
    /// Saca una Empresa contratista antes de su fecha de alta (DECISION_LOG 2026-11-25, «Se anula»): la participación queda
    /// Anulada, sin ningún día dentro del contrato, y no impide que la Empresa vuelva a darse de alta. Mismas guardas comunes
    /// que <see cref="RetirarParticipacion"/>: contrato abierto y una participación activa que no sea la última. Aquí cuenta
    /// como otra activa cualquiera, también una futura; la condición de continuidad es solo de la retirada. Renueva la
    /// Version del contrato.
    /// </summary>
    public void AnularParticipacion(Guid empresaContratistaId, Guid usuarioId, DateTime ahoraUtc) =>
        AnularParticipacionActiva(ParticipacionQueSale("anular la participación de una Empresa contratista", p => p.EmpresaContratistaId == empresaContratistaId),
            usuarioId, ahoraUtc);

    /// <summary>Anula la participación indicada, sin actuar sobre un reingreso posterior de su Empresa contratista.</summary>
    public void AnularParticipacionPorId(Guid participacionId, Guid usuarioId, DateTime ahoraUtc) =>
        AnularParticipacionActiva(ParticipacionQueSale("anular la participación de una Empresa contratista", p => p.Id == participacionId),
            usuarioId, ahoraUtc);

    private void AnularParticipacionActiva(ParticipacionContratoAcceso participacion, Guid usuarioId, DateTime ahoraUtc)
    {
        if (participacion.FechaAlta <= DiaDeNegocio.De(ahoraUtc))
            throw new InvalidOperationException(
                "La Empresa contratista ya ha empezado en el contrato de acceso: su participación se retira, no se anula.");

        participacion.Anular(usuarioId, ahoraUtc);
        RenovarVersion();
    }

    /// <summary>
    /// Las guardas comunes de la salida de una Empresa contratista. El contrato conserva siempre al menos una participación
    /// activa, igual que hoy no existe un contrato sin Empresa contratista; una Anulada, una Retirada o una eliminada no
    /// cuentan (<see cref="ParticipacionContratoAcceso.EstaActiva"/>). Para
    /// quedarse sin ninguna, el contrato se finaliza o se cancela. La retirada añade su condición de continuidad
    /// (<see cref="RetirarParticipacion"/>).
    /// </summary>
    private ParticipacionContratoAcceso ParticipacionQueSale(string accion, Func<ParticipacionContratoAcceso, bool> coincide)
    {
        ExigirEstado(accion, EstadoContratoAcceso.PendienteDeConfirmar, EstadoContratoAcceso.Activo, EstadoContratoAcceso.Suspendido);
        var participacion = _participaciones.SingleOrDefault(p => p.EstaActiva && coincide(p))
            ?? throw new InvalidOperationException("La Empresa contratista no participa en este contrato de acceso.");
        if (_participaciones.Any(p => p.ParticipacionPadreId == participacion.Id && p.EstaActiva))
            throw new InvalidOperationException("Primero retira o anula las Participaciones de las Empresas subcontratadas.");
        if (_participaciones.Count(p => p.EstaActiva) == 1)
            throw new InvalidOperationException(
                "Un contrato de acceso conserva al menos una Empresa contratista: para dejarlo sin ninguna, finalízalo o cancélalo.");
        return participacion;
    }

    /// <summary>
    /// Las coordenadas (Cliente empresarial, Centro) y el inicio no cambian: otro periodo es otro contrato. Las Empresas
    /// contratistas cambian solo con <see cref="AnadirParticipacion"/>, <see cref="RetirarParticipacion"/>,
    /// <see cref="RetirarParticipacionPorId"/>, <see cref="AnularParticipacion"/> y <see cref="AnularParticipacionPorId"/>.
    /// Solo un contrato abierto (Pendiente de confirmar, Activo o Suspendido) se edita, y el fin
    /// contratado solo lo cambia la edición de un contrato Activo: el de un Suspendido se amplía con <see cref="Renovar"/>,
    /// y el de un Pendiente de confirmar no se toca mientras el Tenant TEC no confirme las fechas que se le pidieron. Si
    /// cambia el fin, queda en <see cref="HistorialVigencia"/> como <see cref="OrigenCambioVigencia.Edicion"/>.
    /// Para acortarlo hay que cargar las Participaciones. Ninguna activa puede empezar después del nuevo fin.
    /// </summary>
    public void Actualizar(DateOnly? fechaFin, CambioNotasContrato notas, Guid usuarioId, DateTime ahoraUtc)
    {
        ExigirEstado("editar", EstadoContratoAcceso.PendienteDeConfirmar, EstadoContratoAcceso.Activo, EstadoContratoAcceso.Suspendido);
        var cambiaFin = fechaFin != FinComun;
        if (cambiaFin)
            ExigirEstado("cambiar de fecha de fin al editarlo", EstadoContratoAcceso.Activo);
        ExigirFinNoAnteriorAlInicio(FechaInicio, fechaFin);
        ExigirParticipacionesDentroDe(fechaFin);
        if (notas.Valor?.Length > LongitudMaximaNotas)
            throw new ArgumentException($"Las notas no pueden superar {LongitudMaximaNotas} caracteres.", nameof(notas));

        if (cambiaFin)
            CambiarFin(fechaFin, OrigenCambioVigencia.Edicion, usuarioId, ahoraUtc);
        if (notas.SeFijan)
            EstablecerNotas(notas.Valor);
    }

    /// <summary>
    /// Tipo, propia actividad, nivel máximo de subcontrata y cupos, de una vez (ver <see cref="CondicionesContratoAcceso"/>).
    /// Solo en un contrato Pendiente de confirmar o Activo: las condiciones se fijan antes de que el contrato dé acceso o
    /// mientras lo da, no en uno suspendido ni en uno ya final.
    /// <para>
    /// Devuelve false, sin tocar el contrato ni pedir acción de auditoría, si las condiciones son las que ya tiene: sin
    /// cambio, EF no actualiza la fila y el interceptor de auditoría consumiría la marca sin escribir nada, de modo que una
    /// acción aceptada quedaría sin rastro. El comando lo responde como <c>ContratoAcceso.SinCambios</c>. La guarda de
    /// estado va antes: un contrato que no admite la acción la rechaza aunque las condiciones coincidan.
    /// </para>
    /// </summary>
    public bool FijarCondiciones(CondicionesContratoAcceso condiciones)
    {
        ArgumentNullException.ThrowIfNull(condiciones);
        ExigirEstado("cambiar de condiciones", EstadoContratoAcceso.PendienteDeConfirmar, EstadoContratoAcceso.Activo);
        if (condiciones == Condiciones)
            return false;

        ExigirCadenaValida(condiciones);
        AplicarCondiciones(condiciones);
        _accionAuditoria = RegistroAuditoria.AccionCondicionesFijadas;
        return true;
    }

    /// <summary>
    /// Fija el país de la Empresa contratista (<see cref="PaisEmpresaContratista"/>): dos letras ISO 3166-1 alfa-2, que se
    /// guardan en mayúsculas, o nulo (o en blanco) para «desconocido». Solo en un contrato abierto, como
    /// <see cref="Actualizar"/>. Devuelve false, sin tocar el contrato, si el país es el que ya tiene. Comprueba el formato,
    /// no que el código esté asignado.
    /// </summary>
    public bool FijarPaisEmpresaContratista(string? pais)
    {
        ExigirEstado("cambiar de país de la Empresa contratista",
            EstadoContratoAcceso.PendienteDeConfirmar, EstadoContratoAcceso.Activo, EstadoContratoAcceso.Suspendido);
        var normalizado = NormalizarPais(pais);
        if (normalizado == PaisEmpresaContratista)
            return false;

        PaisEmpresaContratista = normalizado;
        return true;
    }

    /// <summary>
    /// Fija el contacto de la Empresa contratista del alta (<see cref="ContactoNombre"/> y <see cref="ContactoCorreo"/>), los
    /// dos a la vez y recortados. Solo en un contrato abierto, como <see cref="FijarPaisEmpresaContratista"/>. El correo ha de
    /// cumplir <see cref="CorreoDeContacto.TieneFormatoValido"/>, la misma regla que aplican el validador y el handler del
    /// comando; las longitudes se miden, como allí, sobre el valor recortado.
    /// </summary>
    public void EstablecerContacto(string nombre, string correo)
    {
        ExigirEstado("fijar el contacto de la Empresa contratista",
            EstadoContratoAcceso.PendienteDeConfirmar, EstadoContratoAcceso.Activo, EstadoContratoAcceso.Suspendido);
        // Se normalizan los dos antes de asignar: si uno no vale, el contrato no queda con el contacto a medias.
        var nombreNormalizado = NormalizarContacto(nombre, LongitudMaximaContactoNombre, nameof(nombre));
        var correoNormalizado = NormalizarContacto(correo, LongitudMaximaContactoCorreo, nameof(correo));
        if (!CorreoDeContacto.TieneFormatoValido(correoNormalizado))
            throw new ArgumentException("El correo del contacto de la Empresa contratista no es una dirección válida.", nameof(correo));
        ContactoNombre = nombreNormalizado;
        ContactoCorreo = correoNormalizado;
    }

    private static string NormalizarContacto(string valor, int longitudMaxima, string parametro)
    {
        if (string.IsNullOrWhiteSpace(valor))
            throw new ArgumentException("El contacto de la Empresa contratista lleva nombre y correo.", parametro);
        var recortado = valor.Trim();
        if (recortado.Length > longitudMaxima)
            throw new ArgumentException($"El contacto de la Empresa contratista admite como mucho {longitudMaxima} caracteres.", parametro);
        return recortado;
    }

    private static string? NormalizarPais(string? pais)
    {
        if (string.IsNullOrWhiteSpace(pais))
            return null;
        var codigo = pais.Trim().ToUpperInvariant();
        if (codigo.Length != LongitudPais || !codigo.All(c => c is >= 'A' and <= 'Z'))
            throw new ArgumentException("El país es un código ISO 3166-1 alfa-2: dos letras.", nameof(pais));
        return codigo;
    }

    private void ExigirCadenaValida(CondicionesContratoAcceso condiciones, ParticipacionContratoAcceso? nueva = null)
    {
        var activas = _participaciones.Where(p => p.EstaActiva).ToDictionary(p => p.Id);
        if (nueva is not null)
            activas.Add(nueva.Id, nueva);
        var cantidad = 0;
        foreach (var participacion in activas.Values)
        {
            if (participacion.ParticipacionPadreId is null)
                continue;
            cantidad++;
            var actual = participacion;
            var nivel = 0;
            while (actual.ParticipacionPadreId is { } padreId)
            {
                if (!activas.TryGetValue(padreId, out var padre) || padre.ContratoAccesoId != Id
                    || padre.FechaAlta > actual.FechaAlta)
                    throw new InvalidOperationException("La Participación padre debe estar activa en este contrato desde el alta de la Empresa subcontratada.");
                if (++nivel > condiciones.NivelMaximoEfectivo)
                    throw new InvalidOperationException("Se supera el nivel máximo de subcontratación del contrato de acceso.");
                actual = padre;
            }
        }
        if (condiciones.CupoSubcontratas is not { } cupo)
            return;
        if (cantidad > cupo)
            throw new InvalidOperationException("Se supera el límite de Empresas subcontratadas del contrato de acceso.");
        if (nueva is null)
            return;

        // Una incorporación retroactiva también ocupa plaza durante las Participaciones ya retiradas.
        var cambios = new SortedDictionary<DateOnly, int>();
        foreach (var p in _participaciones)
        {
            if (p.ParticipacionPadreId is null || p.EstaEliminado || p.Estado == EstadoParticipacionContrato.Anulada
                || p.FechaRetirada <= nueva.FechaAlta)
                continue;
            var inicio = p.FechaAlta > nueva.FechaAlta ? p.FechaAlta : nueva.FechaAlta;
            cambios[inicio] = cambios.GetValueOrDefault(inicio) + 1;
            if (p.FechaRetirada is { } fin)
                cambios[fin] = cambios.GetValueOrDefault(fin) - 1;
        }
        var plazas = 1;
        foreach (var cambio in cambios.Values)
        {
            plazas += cambio;
            if (plazas > cupo)
                throw new InvalidOperationException("El límite de Empresas subcontratadas se supera desde la fecha de alta solicitada.");
        }
    }

    private void ExigirParticipacionesDentroDe(DateOnly? fechaFin)
    {
        if (fechaFin is { } fin && (FechaFin is null || fin < FechaFin)
            && _participaciones.FirstOrDefault(p => p.EstaActiva && p.FechaAlta > fin) is { } posterior)
            throw new ParticipacionPosteriorAlNuevoFinException(posterior.Id, posterior.FechaAlta);
    }

    private void ExigirRespuestaCompatible(CondicionesContratoAcceso nuevas)
    {
        if ((Estado == EstadoContratoAcceso.Activo && nuevas.PropiaActividad == PropiaActividadContrato.NoLoSe)
            || (PropiaActividad == PropiaActividadContrato.NoLoSe && nuevas.PropiaActividad is null))
            throw new InvalidOperationException("Indica si el trabajo es de la propia actividad del Cliente empresarial.");
    }

    private void ExigirPropiaActividadParaActivar()
    {
        if (PropiaActividad == PropiaActividadContrato.NoLoSe)
            throw new InvalidOperationException("Antes de activar el contrato hay que resolver la pregunta sobre propia actividad.");
    }

    private void AplicarCondiciones(CondicionesContratoAcceso condiciones)
    {
        ExigirRespuestaCompatible(condiciones);
        Tipo = condiciones.Tipo;
        PropiaActividad = condiciones.PropiaActividad;
        NivelMaxSubcontrata = condiciones.NivelMaxSubcontrata;
        CupoTrabajadores = condiciones.CupoTrabajadores;
        CupoSubcontratas = condiciones.CupoSubcontratas;
        MotivoCupo = condiciones.MotivoCupo;
        CupoTrabajadoresSubcontratista = condiciones.CupoTrabajadoresSubcontratista;
    }

    /// <summary>
    /// Renovar amplía la vigencia sin cambiar de estado (duda 3): solo un contrato Activo o Suspendido, con fin contratado,
    /// y a un fin posterior. Queda en <see cref="HistorialVigencia"/> como <see cref="OrigenCambioVigencia.Renovacion"/>.
    /// </summary>
    public void Renovar(DateOnly nuevaFechaFin, Guid usuarioId, DateTime ahoraUtc)
    {
        ExigirEstado("renovar", EstadoContratoAcceso.Activo, EstadoContratoAcceso.Suspendido);
        if (FinComun is not { } finActual)
            throw new InvalidOperationException("Un contrato de acceso sin fecha de fin no se renueva: ya es indefinido.");
        if (nuevaFechaFin <= finActual)
            throw new ArgumentException("Renovar amplía la vigencia: el fin nuevo tiene que ser posterior al actual.", nameof(nuevaFechaFin));

        CambiarFin(nuevaFechaFin, OrigenCambioVigencia.Renovacion, usuarioId, ahoraUtc);
        _accionAuditoria = RegistroAuditoria.AccionRenovado;
    }

    /// <summary>El Tenant TEC confirma el contrato (B-09 lo conecta): Pendiente de confirmar → Activo.</summary>
    public void ConfirmarPorTenantContratista()
    {
        ExigirEstado("confirmar", EstadoContratoAcceso.PendienteDeConfirmar);
        ExigirPropiaActividadParaActivar();
        Estado = EstadoContratoAcceso.Activo;
    }

    /// <summary>El Tenant TEC rechaza el contrato (B-09 lo conecta): Pendiente de confirmar → Rechazado, final.</summary>
    public void RechazarPorTenantContratista()
    {
        ExigirEstado("rechazar", EstadoContratoAcceso.PendienteDeConfirmar);
        Estado = EstadoContratoAcceso.Rechazado;
    }

    /// <summary>Activo → Suspendido. Conserva la vigencia pactada y las asignaciones.</summary>
    public void Suspender()
    {
        ExigirEstado("suspender", EstadoContratoAcceso.Activo);
        Estado = EstadoContratoAcceso.Suspendido;
        _accionAuditoria = RegistroAuditoria.AccionSuspendido;
    }

    /// <summary>Suspendido → Activo, siempre que no exista un cierre real.</summary>
    public void Reanudar()
    {
        ExigirEstado("reanudar", EstadoContratoAcceso.Suspendido);
        ExigirPropiaActividadParaActivar();
        Estado = EstadoContratoAcceso.Activo;
        _accionAuditoria = RegistroAuditoria.AccionReanudado;
    }

    /// <summary>
    /// Finaliza el contrato, final, con el cierre real en <paramref name="fechaCierre"/>: desde Activo, o desde Suspendido
    /// si ya ha empezado (<paramref name="hoy"/> no anterior a su inicio; DECISION_LOG 2026-12-06, «Finalizar contrato»
    /// también en Suspendido ya empezado: un contrato vinculado por error tiene que poder salir, porque un vínculo no se
    /// deshace). Lo usa <c>CerrarContratoAccesoCommand</c>; la cascada a asignaciones y subcontratas entra con B-18, y es la
    /// misma desde los dos estados: la misma acción de auditoría aquí y el mismo hecho <c>ContratoAccesoFinalizado</c> en
    /// el comando.
    /// <para>
    /// Un Activo pasa a <see cref="EstadoContratoAcceso.Finalizado"/> en el acto. Desde ese momento no cuenta para la
    /// aptitud, la portería ni la emisión de credenciales, que solo cuentan un Activo; sí sigue dando lectura documental
    /// entre Tenants hasta su cierre real, inclusive (<see cref="VigenteEn"/>; decisión de Chris del 2026-12-10, R1-01: los
    /// días entre Finalizado y el cierre real dan lectura documental, también de la Información del Centro). Un Suspendido
    /// conserva <see cref="Estado"/> Suspendido con el cierre real, que es Finalizado para las transiciones y para lo que se
    /// muestra (<see cref="EstadoEfectivo"/>), y no da acceso ningún día: pasarlo a Finalizado con un cierre de hoy o futuro
    /// le devolvería la lectura entre Tenants de la base (<c>"Estado" IN ('Activo', 'Finalizado')</c>) que la suspensión le
    /// retiró. Falla cerrado, y la base lo congela
    /// así: <c>TR_ContratosAcceso_CierreIrreversible</c> no deja cambiar el estado de un contrato con cierre real salvo
    /// Activo → Finalizado.
    /// </para>
    /// <para>
    /// Un Suspendido que aún no ha empezado no se finaliza, como hasta ahora (su baja es Eliminar). Sin
    /// <paramref name="hoy"/> no se sabe si empezó, así que un Suspendido se rechaza: falla cerrado.
    /// </para>
    /// </summary>
    public void Finalizar(DateOnly fechaCierre, DateOnly? hoy = null)
    {
        // ExigirEstado ya rechaza un contrato con cierre real y nombra su estado efectivo: un Cancelado con cierre de la
        // versión anterior dice «Cancelado», no «ya está cerrado» (que es solo el Finalizado).
        ExigirEstado("finalizar", EstadoContratoAcceso.Activo, EstadoContratoAcceso.Suspendido);
        if (Estado == EstadoContratoAcceso.Suspendido && (hoy is not { } dia || dia < FechaInicio))
            throw new InvalidOperationException(
                "Un contrato de acceso suspendido que aún no ha empezado no se puede finalizar: se elimina.");
        if (fechaCierre < FechaInicio)
            throw new ArgumentException("La fecha de cierre no puede ser anterior a la de inicio.", nameof(fechaCierre));

        FechaCierreReal = fechaCierre;
        if (Estado == EstadoContratoAcceso.Activo)
            Estado = EstadoContratoAcceso.Finalizado;
        _accionAuditoria = RegistroAuditoria.AccionFinalizado;
    }

    /// <summary>
    /// D-21 (DECISION_LOG 2026-11-14): «Cancelado» es la baja antes de empezar, sin actividad. Solo desde Pendiente de
    /// confirmar o Activo, con <paramref name="hoy"/> anterior al inicio y sin actividad (la mide quien llama: hoy, las
    /// copias de evidencia del contrato). Final: no da acceso nunca, tampoco desde su fecha de inicio.
    /// </summary>
    public void Cancelar(DateOnly hoy, bool tieneActividad)
    {
        ExigirEstado("cancelar", EstadoContratoAcceso.PendienteDeConfirmar, EstadoContratoAcceso.Activo);
        if (hoy >= FechaInicio)
            throw new InvalidOperationException("Un contrato de acceso que ya empezó no se cancela: se finaliza.");
        if (tieneActividad)
            throw new InvalidOperationException("Un contrato de acceso con actividad no se cancela.");

        Estado = EstadoContratoAcceso.Cancelado;
        _accionAuditoria = RegistroAuditoria.AccionCancelado;
    }

    /// <summary>
    /// DN1 (DECISION_LOG 2026-11-15): baja lógica de un contrato, solo si está Cancelado o no ha empezado
    /// (<paramref name="hoy"/> anterior al inicio). Uno que ya empezó y no se canceló se finaliza, no se elimina. No cambia
    /// el estado: marca el contrato como eliminado (el runtime no tiene DELETE sobre <c>ContratosAcceso</c>).
    /// </summary>
    public void Eliminar(DateOnly hoy, Guid usuarioId)
    {
        if (EstadoEfectivo != EstadoContratoAcceso.Cancelado && hoy >= FechaInicio)
            throw new InvalidOperationException(
                $"Un contrato de acceso en estado {EstadoEfectivo} que ya empezó no se puede eliminar: solo uno Cancelado o que no ha empezado.");

        MarcarComoEliminado(usuarioId);
    }

    /// <summary>
    /// Vincula el contrato con el Tenant de la Empresa contratista. <b>Una sola vez</b>: un vínculo equivocado se
    /// corrige cerrando este contrato y creando otro, nunca cambiándolo. Cambiar el vínculo después de que el Tenant
    /// de la Empresa contratista haya concedido su autorización de lectura redirigiría en silencio esa lectura hacia
    /// los Documentos de otro Tenant, con la autorización que dio un tercero. La base lo repite con el trigger
    /// <c>TR_ContratosAcceso_TenantContratistaUnaVez</c>: escrito el vínculo, no cambia ni se vacía para ningún rol.
    ///
    /// <para>
    /// Tampoco puede ser el propio Tenant del contrato. <see cref="EntidadConTenant.TenantId"/> solo se conoce aquí
    /// cuando el contrato ya se guardó (lo sella el interceptor al guardar): para un contrato recién creado la
    /// comprobación la hace la base, con el CHECK <c>CK_ContratosAcceso_TenantContratistaAjeno</c>. El vínculo por CIF no
    /// pasa por este método: lo escribe la función <c>app_inbound_vincular_contrato_por_cif</c>, que tampoco admite el
    /// Tenant del contexto (<c>app_inbound_tenant_tec_elegible</c>), y el atajo «como en el contrato más reciente»
    /// (<c>VincularComoEnContratoCommand</c>) lo llama con un contrato ya guardado.
    /// </para>
    ///
    /// <para>
    /// Desde IN-44, parte 2b1, la base copia este vínculo a las participaciones de <see cref="EmpresaContratistaId"/>
    /// (<see cref="ParticipacionContratoAcceso.TenantContratistaId"/>, disparador
    /// <c>TR_ContratosAcceso_CopiaTenantContratista</c>), que no admiten otro valor; este método lo refleja en las que el
    /// contrato tenga cargadas. La lectura entre Tenants de la base (funciones <c>app_inbound_*</c>) decide desde la parte
    /// 2b3 por la participación vigente, y desde la parte 2c1 también la aptitud y la comprobación de credencial
    /// (<see cref="ParticipacionVigenteDe"/>), así que retirar o anular la participación cierra esa lectura y ese acceso
    /// aunque esta columna siga vinculada. El informe de cumplimiento y la reclamación de requisitos valoran por
    /// Participación vigente con vínculo único en el contrato para ese Tenant TEC. La reclamación también cuenta las
    /// Participaciones vigentes sin vínculo único. Las caducidades siguen leyendo esta columna de compatibilidad.
    /// </para>
    /// </summary>
    public void VincularTenantContratista(Guid tenantContratistaId)
    {
        if (tenantContratistaId == Guid.Empty)
            throw new ArgumentException("El Tenant de la Empresa contratista es obligatorio.", nameof(tenantContratistaId));
        if (tenantContratistaId == TenantId)
            throw new ArgumentException(
                "El Tenant de la Empresa contratista no puede ser el propio Tenant del contrato.", nameof(tenantContratistaId));
        if (TenantContratistaId is not null)
            throw new InvalidOperationException(
                "El contrato de acceso ya está vinculado con el Tenant de la Empresa contratista: para corregirlo, cierra este contrato y crea otro.");

        TenantContratistaId = tenantContratistaId;
        foreach (var participacion in _participaciones.Where(p => p.EmpresaContratistaId == EmpresaContratistaId))
            participacion.ReflejarTenantContratista(tenantContratistaId);
    }

    /// <summary>
    /// La participación con la que el Tenant TEC <paramref name="tenantContratistaId"/> cuenta en este contrato en
    /// <paramref name="dia"/> (IN-44, D1 y D3): la única vigente (<see cref="ParticipacionContratoAcceso.VigenteEn"/>) con
    /// ese <see cref="ParticipacionContratoAcceso.TenantContratistaId"/>. <c>null</c> si no tiene ninguna (retirada, anulada,
    /// sin empezar o de otro Tenant TEC) y también si tiene más de una: no se elige entre dos, falla cerrado. No mira la
    /// vigencia del contrato (<see cref="VigenteEn"/>). Necesita <see cref="Participaciones"/> cargadas: sin ellas responde
    /// <c>null</c>.
    /// </summary>
    public ParticipacionContratoAcceso? ParticipacionVigenteDe(Guid tenantContratistaId, DateOnly dia)
    {
        var suyas = _participaciones.Where(p => p.TenantContratistaId == tenantContratistaId && p.VigenteEn(dia)).Take(2).ToList();
        return suyas.Count == 1 ? suyas[0] : null;
    }

    /// <summary>
    /// ¿Está vigente el contrato en <paramref name="fecha"/>? No eliminado, en estado Activo o Finalizado, ya empezado, sin
    /// pasar su fin contratado y sin pasar su cierre real; el día de inicio, el de fin y el de cierre cuentan como
    /// vigentes. Es el periodo de la lectura documental entre Tenants, que incluye los días entre Finalizado y el cierre real
    /// (decisión de Chris del 2026-12-10, R1-01; también la Información del Centro). La aptitud, la portería y la emisión de
    /// credenciales exigen además el estado Activo: un Finalizado no da acceso físico ningún día. Pendiente de confirmar, Rechazado y Cancelado no dan acceso nunca (X-1: hasta confirmar, el Tenant TCE no
    /// recibe nada). Suspendido tampoco, a falta de decidir qué deja ver una suspensión (B-18): falla cerrado, también el
    /// Suspendido finalizado (<see cref="Finalizar"/>), que conserva el estado Suspendido con su cierre real. Es la
    /// versión en memoria de <see cref="EstaVigenteEn"/>: un test de dominio comprueba que las dos coinciden en cada borde.
    /// </summary>
    public bool VigenteEn(DateOnly fecha) =>
        !EstaEliminado
        && (Estado == EstadoContratoAcceso.Activo || Estado == EstadoContratoAcceso.Finalizado)
        && FechaInicio <= fecha
        && (FechaFin == null || fecha <= FechaFin)
        && (FechaCierreReal == null || fecha <= FechaCierreReal);

    /// <summary>
    /// La Empresa contratista del alta (<see cref="EmpresaContratistaId"/>, la del contacto) conserva una participación
    /// Activa, empezada o futura. Necesita <see cref="Participaciones"/> cargadas: sin ellas responde que no.
    /// </summary>
    public bool SigueLaEmpresaDelContacto() => _participaciones.Any(p =>
        !p.EstaEliminado && p.EmpresaContratistaId == EmpresaContratistaId && p.Estado == EstadoParticipacionContrato.Activa);

    /// <summary>
    /// El criterio de <see cref="VigenteEn"/> como expresión traducible a SQL, para las consultas que filtran contratos
    /// vigentes en un día sin cargarlos.
    /// </summary>
    public static Expression<Func<ContratoAcceso, bool>> EstaVigenteEn(DateOnly fecha) =>
        c => !c.EstaEliminado
             && (c.Estado == EstadoContratoAcceso.Activo || c.Estado == EstadoContratoAcceso.Finalizado)
             && c.FechaInicio <= fecha
             && (c.FechaFin == null || fecha <= c.FechaFin)
             && (c.FechaCierreReal == null || fecha <= c.FechaCierreReal);

    private void CambiarFin(DateOnly? fechaFin, OrigenCambioVigencia origen, Guid usuarioId, DateTime ahoraUtc)
    {
        if (InicioGeneralSiAcotado is not null && fechaFin < FechaFin)
            throw new ArgumentException("El fin del contrato general dejaría fuera una Participación.", nameof(fechaFin));

        // El historial registra el fin contratado, también si todas las Participaciones están acotadas.
        _historialVigencia.Add(new HistorialVigenciaContrato(Id, FinComun, fechaFin, origen, usuarioId, ahoraUtc));
        if (InicioGeneralSiAcotado is not null)
            FinGeneralSiAcotado = fechaFin;
        else
            FechaFin = fechaFin;
    }

    /// <summary>
    /// Guarda de lo que cambia lo que el contrato pide o en qué se trabaja en él (B15b-5): dar de alta o cambiar un ajuste de
    /// requisito, alargar su fin (a un día posterior o sin fin) y añadir una Actividad. Solo en un contrato abierto, como su
    /// edición (Pendiente de confirmar, Activo o Suspendido, sin cierre real: <see cref="ExigirEstado"/>), y con días dentro del
    /// contrato: ni el primer día ni, si lo hay, el último pasan de su fin contratado. Acortar el fin de un ajuste, anularlo y
    /// quitar una Actividad solo reducen, y no la piden. El primer día que se elige para un ajuste tampoco es anterior al
    /// inicio del contrato: <see cref="ExigirAjustableDesde"/>.
    /// </summary>
    public void ExigirAjustable(DateOnly primerDia, DateOnly? ultimoDia)
    {
        ExigirEstado("cambiar en sus requisitos ni en sus Actividades",
            EstadoContratoAcceso.PendienteDeConfirmar, EstadoContratoAcceso.Activo, EstadoContratoAcceso.Suspendido);
        if (FechaFin is { } fin && (primerDia > fin || ultimoDia > fin))
            throw new ArgumentException("Las fechas no pasan del fin del contrato de acceso.", nameof(primerDia));
    }

    /// <summary>
    /// <see cref="ExigirAjustable"/> para el primer día que se elige para un ajuste de requisito (decisión del 2026-12-08): el
    /// del alta y el nuevo inicio de uno que aún no ha empezado y se edita, que además no es anterior al inicio del contrato. Antes de que
    /// empiece el contrato no vale nada en él. Queda fuera lo que no elige primer día: el sustituto desde mañana de un ajuste
    /// en vigor y alargar el fin, que siguen con <see cref="ExigirAjustable"/>, y la Actividad, que tiene su propia guarda
    /// (<see cref="ActividadContrato"/>).
    /// </summary>
    public void ExigirAjustableDesde(DateOnly primerDia, DateOnly? ultimoDia)
    {
        ExigirAjustable(primerDia, ultimoDia);
        if (primerDia < FechaInicio)
            throw new ArgumentException("Un ajuste no empieza antes que su contrato de acceso.", nameof(primerDia));
    }

    /// <summary>
    /// Ninguna transición sale de un estado final, y un contrato con cierre real lo está aunque la columna diga otra cosa
    /// (<see cref="EstadoEfectivo"/>): por eso la guarda exige también que no haya cierre real.
    /// </summary>
    private void ExigirEstado(string accion, params EstadoContratoAcceso[] permitidos)
    {
        if (FechaCierreReal is not null || !permitidos.Contains(Estado))
            throw new InvalidOperationException($"Un contrato de acceso en estado {EstadoEfectivo} no se puede {accion}.");
    }

    // Solo campo: sin propiedad, EF no lo mapea y nunca llega a la base de datos (patrón de AcreditacionDocumentoPlataforma).
    private string? _accionAuditoria;

    string? IAccionAuditoriaPropia.ConsumirAccionAuditoria()
    {
        var accion = _accionAuditoria;
        _accionAuditoria = null;
        return accion;
    }

    private static void ExigirFinNoAnteriorAlInicio(DateOnly fechaInicio, DateOnly? fechaFin)
    {
        if (fechaFin is not null && fechaFin < fechaInicio)
            throw new ArgumentException("La fecha de fin no puede ser anterior a la de inicio.", nameof(fechaFin));
    }

    private void EstablecerNotas(string? notas)
    {
        if (notas?.Length > LongitudMaximaNotas)
            throw new ArgumentException($"Las notas no pueden superar {LongitudMaximaNotas} caracteres.", nameof(notas));

        Notas = notas;
    }
}
