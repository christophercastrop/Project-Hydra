using CaeManager.Domain.Common;

namespace CaeManager.Domain.Documentos;

/// <summary>
/// Instancia de un TipoDocumento asociada a un Trabajador, un Cliente, una
/// Empresa, un Vehículo o un Proyecto (nunca más de uno — ver
/// <see cref="DeTrabajador"/>/<see cref="DeCliente"/>/<see cref="DeEmpresa"/>/
/// <see cref="DeVehiculo"/>/<see cref="DeProyecto"/>), según el
/// <see cref="Documentos.AmbitoAplicacion"/> de su TipoDocumento — p. ej. RLC/ITA/RNT
/// son documentos de Cliente, un formulario de higiene personalizado puede
/// ser de Empresa, la mayoría (apto médico, EPIS, formación...) son de
/// Trabajador, y la documentación de requerimiento de una obra nueva
/// (licencias, certificados de instalación) es de Proyecto.
/// </summary>
public class Documento : EntidadBase
{
    public const int LongitudMaximaArchivoUrl = 500;
    public const int LongitudMaximaComentarios = 1000;

    public Guid? TrabajadorId { get; private set; }
    public Guid? ClienteId { get; private set; }
    public Guid? EmpresaId { get; private set; }
    public Guid? VehiculoId { get; private set; }
    public Guid? ProyectoId { get; private set; }
    public Guid TipoDocumentoId { get; private set; }
    public DateOnly FechaEmision { get; private set; }
    /// <summary>
    /// Solo tiene valor cuando <see cref="EstadoVigencia"/> es
    /// <see cref="EstadoVigenciaDocumento.VenceEnFecha"/>. Nula NO significa
    /// «no caduca»: para eso está <see cref="EstadoVigencia"/>. Léase siempre
    /// a través de <see cref="Vigencia"/>.
    /// </summary>
    public DateOnly? FechaVencimiento { get; private set; }

    /// <summary>
    /// Estado explícito de la vigencia: sin confirmar, no caduca o vence en
    /// <see cref="FechaVencimiento"/>. Se persiste junto a la fecha y los dos
    /// los vigila <c>CK_Documentos_EstadoVigenciaCoherente</c>.
    /// </summary>
    public EstadoVigenciaDocumento EstadoVigencia { get; private set; }

    /// <summary>La vigencia como valor único; revienta si la fila es incoherente.</summary>
    public VigenciaDocumento Vigencia => VigenciaDocumento.Rehidratar(EstadoVigencia, FechaVencimiento);
    public string? ArchivoUrl { get; private set; }
    public string? Comentarios { get; private set; }

    /// <summary>
    /// DCR-19: hasta ahora un documento sin propietario "mentía" devolviendo
    /// <see cref="AmbitoAplicacion.Empresa"/> por defecto. El constructor
    /// impide que eso ocurra para un agregado recién creado (ver
    /// <see cref="Documento(Guid?, Guid?, Guid?, Guid?, Guid?, Guid, DateOnly, VigenciaDocumento, string?, string?)"/>),
    /// pero EF Core materializa las filas existentes por el constructor SIN
    /// parámetros (confirmado por inspección del <c>ConstructorBinding</c> del
    /// modelo: usa <c>Documento()</c>, no el privado con parámetros), así que
    /// esa guarda no protege una fila que ya hubiera quedado inválida en base.
    /// La única defensa real para una fila materializada es que este
    /// <c>throw</c> haga fallar ruidosamente en vez de inventar un propietario
    /// — la constraint <c>CK_Documentos_PropietarioXor</c>
    /// (<c>DocumentoConfiguration</c>, migración
    /// <c>RendimientoBusquedasYCheckXorDocumento</c> del 2026-08-01) es la que
    /// impide que esa fila llegue a existir.
    ///
    /// Cuenta los cinco, no se limita a mirar cuál es el primero no-nulo: una
    /// cadena de <c>is not null ? ... : ...</c> que se detiene en el primer
    /// match "resolvería" una fila con dos propietarios devolviendo el
    /// primero en vez de fallar — el mismo defecto que esta propiedad existe
    /// para eliminar, solo que con dos en vez de con cero.
    /// </summary>
    public AmbitoAplicacion Ambito
    {
        get
        {
            if (Propietarios.Count(id => id is not null) != 1)
                throw new InvalidOperationException(
                    "Documento sin exactamente un propietario entre Trabajador, Cliente, Empresa, Vehículo y " +
                    "Proyecto: viola CK_Documentos_PropietarioXor. Esto no puede ocurrir para un documento " +
                    "creado por las factorías de este agregado — indica una fila inválida materializada desde " +
                    "base de datos.");

            return TrabajadorId is not null ? AmbitoAplicacion.Trabajador
                : ClienteId is not null ? AmbitoAplicacion.Cliente
                : VehiculoId is not null ? AmbitoAplicacion.Vehiculo
                : ProyectoId is not null ? AmbitoAplicacion.Proyecto
                : AmbitoAplicacion.Empresa;
        }
    }

    /// <summary>Las cinco anclas de propietario, en un orden fijo: <see cref="Ambito"/> las cuenta y <see cref="SustituirPor"/> las compara.</summary>
    private Guid?[] Propietarios => [TrabajadorId, ClienteId, EmpresaId, VehiculoId, ProyectoId];

    private Documento()
    {
    }

    private Documento(
        Guid? trabajadorId,
        Guid? clienteId,
        Guid? empresaId,
        Guid? vehiculoId,
        Guid? proyectoId,
        Guid tipoDocumentoId,
        DateOnly fechaEmision,
        VigenciaDocumento vigencia,
        string? archivoUrl,
        string? comentarios,
        Guid? idReservado,
        AutorVersionDocumento autor,
        DestinatarioDocumento? destinatario = null)
    {
        if (idReservado == Guid.Empty)
            throw new ArgumentException("El Id reservado no puede estar vacío.", nameof(idReservado));

        if (tipoDocumentoId == Guid.Empty)
            throw new ArgumentException("El documento debe tener un tipo de documento.", nameof(tipoDocumentoId));

        // DCR-19: un Documento tiene exactamente un propietario entre las
        // cinco anclas — mismo backstop que CK_Documentos_PropietarioXor
        // (DocumentoConfiguration), pero esta guarda solo alcanza a un
        // agregado construido por este constructor, no a una fila
        // materializada por EF (ver comentario de Ambito).
        var numeroDePropietarios = new[] { trabajadorId, clienteId, empresaId, vehiculoId, proyectoId }
            .Count(id => id is not null);
        if (numeroDePropietarios != 1)
            throw new ArgumentException(
                "El documento debe tener exactamente un propietario entre Trabajador, Cliente, Empresa, " +
                $"Vehículo y Proyecto (CK_Documentos_PropietarioXor); tiene {numeroDePropietarios}.",
                nameof(trabajadorId));

        if (idReservado is { } id)
            Id = id;

        TrabajadorId = trabajadorId;
        ClienteId = clienteId;
        EmpresaId = empresaId;
        VehiculoId = vehiculoId;
        ProyectoId = proyectoId;
        TipoDocumentoId = tipoDocumentoId;
        CorregirVigencia(fechaEmision, vigencia);
        // Una referencia hecha solo de espacios (de cualquier categoría Unicode: U+00A0, U+2007, U+202F, U+3000...)
        // es «sin archivo», no un archivo. Sin esto, Documento nacía «con archivo» pese a no tener ninguno: los
        // llamadores que deciden con string.IsNullOrWhiteSpace de .NET se saltaban la verificación del contenido, y
        // las consultas EF, que Npgsql traduce a btrim (solo recorta espacios ASCII), lo contaban como archivo.
        ArchivoUrl = string.IsNullOrWhiteSpace(archivoUrl) ? null : archivoUrl;
        Comentarios = comentarios;
        SubidoPorUsuarioId = autor.UsuarioId;
        SubidoPorActorRealUsuarioId = autor.ActorRealUsuarioId;
        DestinatarioTenantTceId = destinatario?.TenantTceId;
        DestinatarioCentroTceId = destinatario?.CentroId;
    }

    public static Documento DeTrabajador(
        Guid trabajadorId,
        Guid tipoDocumentoId,
        DateOnly fechaEmision,
        VigenciaDocumento vigencia,
        string? archivoUrl = null,
        string? comentarios = null,
        Guid? idReservado = null,
        AutorVersionDocumento autor = default,
        DestinatarioDocumento? destinatario = null)
    {
        if (trabajadorId == Guid.Empty)
            throw new ArgumentException("El documento debe pertenecer a un trabajador.", nameof(trabajadorId));

        return new Documento(trabajadorId, null, null, null, null, tipoDocumentoId, fechaEmision, vigencia, archivoUrl, comentarios, idReservado, autor, destinatario);
    }

    public static Documento DeCliente(
        Guid clienteId,
        Guid tipoDocumentoId,
        DateOnly fechaEmision,
        VigenciaDocumento vigencia,
        string? archivoUrl = null,
        string? comentarios = null,
        Guid? idReservado = null,
        AutorVersionDocumento autor = default)
    {
        if (clienteId == Guid.Empty)
            throw new ArgumentException("El documento debe pertenecer a un cliente.", nameof(clienteId));

        return new Documento(null, clienteId, null, null, null, tipoDocumentoId, fechaEmision, vigencia, archivoUrl, comentarios, idReservado, autor);
    }

    public static Documento DeEmpresa(
        Guid empresaId,
        Guid tipoDocumentoId,
        DateOnly fechaEmision,
        VigenciaDocumento vigencia,
        string? archivoUrl = null,
        string? comentarios = null,
        Guid? idReservado = null,
        AutorVersionDocumento autor = default,
        DestinatarioDocumento? destinatario = null)
    {
        if (empresaId == Guid.Empty)
            throw new ArgumentException("El documento debe pertenecer a una empresa.", nameof(empresaId));

        return new Documento(null, null, empresaId, null, null, tipoDocumentoId, fechaEmision, vigencia, archivoUrl, comentarios, idReservado, autor, destinatario);
    }

    public static Documento DeVehiculo(
        Guid vehiculoId,
        Guid tipoDocumentoId,
        DateOnly fechaEmision,
        VigenciaDocumento vigencia,
        string? archivoUrl = null,
        string? comentarios = null,
        Guid? idReservado = null,
        AutorVersionDocumento autor = default)
    {
        if (vehiculoId == Guid.Empty)
            throw new ArgumentException("El documento debe pertenecer a un vehículo.", nameof(vehiculoId));

        return new Documento(null, null, null, vehiculoId, null, tipoDocumentoId, fechaEmision, vigencia, archivoUrl, comentarios, idReservado, autor);
    }

    public static Documento DeProyecto(
        Guid proyectoId,
        Guid tipoDocumentoId,
        DateOnly fechaEmision,
        VigenciaDocumento vigencia,
        string? archivoUrl = null,
        string? comentarios = null,
        Guid? idReservado = null,
        AutorVersionDocumento autor = default)
    {
        if (proyectoId == Guid.Empty)
            throw new ArgumentException("El documento debe pertenecer a un proyecto.", nameof(proyectoId));

        return new Documento(null, null, null, null, proyectoId, tipoDocumentoId, fechaEmision, vigencia, archivoUrl, comentarios, idReservado, autor);
    }

    /// <summary>
    /// Corrige la fecha de emisión y la vigencia <b>de este mismo registro</b>: la corrección de un dato mal
    /// leído (revisión de la IA, edición del Gestor CAE), no una renovación. Renovar un documento es subir
    /// uno nuevo que lo sustituye (<see cref="SustituirPor"/>): el anterior pasa al historial, y este método no
    /// puede hacerlo porque pisa las fechas del propio registro: <c>RenovarDocumentoCommand</c> con archivo nuevo
    /// crea el registro nuevo (<see cref="NuevoDelMismoTitular"/>) y sustituye al anterior. <b>El historial es
    /// inmutable</b>: un documento ya sustituido rechaza la corrección (lanza), porque dejaría de ser la evidencia
    /// de lo que estuvo en uso. La vigencia la
    /// decide el llamador (Application): la calcula con CalculadoraEstadoDocumento cuando el TipoDocumento
    /// tiene vencimiento automático, o la confirma el Gestor CAE a mano. Una vigencia sin confirmar queda
    /// <see cref="VigenciaDocumento.SinConfirmar"/>, nunca «no caduca».
    /// </summary>
    public void CorregirVigencia(DateOnly fechaEmision, VigenciaDocumento vigencia)
    {
        ExigirNoSustituido(nameof(CorregirVigencia));
        if (fechaEmision > DiaDeNegocio.Hoy())
            throw new ArgumentException("La fecha de emisión no puede ser futura.", nameof(fechaEmision));
        if (vigencia.FechaVencimiento is { } fecha && fecha < fechaEmision)
            throw new ArgumentException("La fecha de vencimiento no puede ser anterior a la de emisión.", nameof(vigencia));

        FechaEmision = fechaEmision;
        EstadoVigencia = vigencia.Estado;
        FechaVencimiento = vigencia.FechaVencimiento;
    }

    /// <summary>
    /// Id del documento que sustituyó a este, o null si sigue operativo. Se persiste con
    /// <see cref="SustituidoEnUtc"/> y <see cref="MotivoSustitucion"/>: las tres columnas son nulas a la vez o
    /// ninguna lo es (<c>CK_Documentos_SustitucionCoherente</c>), y la FK compuesta con el Tenant impide que
    /// apunte a un documento de otro Tenant propietario.
    /// </summary>
    public Guid? SustituidoPorDocumentoId { get; private set; }

    /// <summary>Cuándo se sustituyó, o null si sigue operativo.</summary>
    public DateTime? SustituidoEnUtc { get; private set; }

    /// <summary>Por qué se sustituyó (auditoría), o null si sigue operativo.</summary>
    public MotivoSustitucionDocumento? MotivoSustitucion { get; private set; }

    /// <summary>
    /// Usuario que subió esta versión del documento (cada versión es una fila de Documentos), o null si no hay
    /// persona detrás: las filas anteriores a la columna, los seeders y los procesos de sistema (D-12.1: sin autor,
    /// se pueden validar). Sigue el reparto de <c>RegistroAuditoria</c>: el usuario efectivo, que en una
    /// impersonación es el Usuario simulado. Sin FK a AspNetUsers: el usuario puede pertenecer a otro Tenant (un
    /// Gestor CAE de un Operador CAE externo) y la cuenta se anonimiza, así que el identificador se conserva como dato
    /// y no como referencia.
    /// </summary>
    /// <remarks>D-12 (nadie valida una versión que subió él mismo). Solo lo asigna el nacimiento de la versión, con el
    /// <see cref="AutorVersionDocumento"/> que recibe: las factorías y <see cref="NuevoDelMismoTitular"/>. Nada lo
    /// cambia después, ni siquiera <see cref="AdjuntarArchivo"/> (la firma en campo reescribe el archivo de la misma
    /// versión, y su firmante queda en <c>FirmaEnCampoDocumento</c>).</remarks>
    public Guid? SubidoPorUsuarioId { get; private set; }

    /// <summary>
    /// Actor real que subió esta versión, o null si no hay persona detrás. Se separa de
    /// <see cref="SubidoPorUsuarioId"/> para que una subida hecha en impersonación no confunda al Actor real con el
    /// Usuario simulado; fuera de una impersonación los dos valen lo mismo. Mismas reglas que
    /// <see cref="SubidoPorUsuarioId"/>: sin FK y asignado solo al nacer la versión.
    /// </summary>
    public Guid? SubidoPorActorRealUsuarioId { get; private set; }

    /// <summary>
    /// Tenant TCE para el que se hizo, o null si es general (CA-17). Lo fija el alta y nada lo cambia después: pasar de
    /// específico a general lo abriría a los demás Tenants TCE. La base lo impide también.
    /// </summary>
    public Guid? DestinatarioTenantTceId { get; private set; }

    /// <summary>Centro de ese Tenant TCE, o null si vale para todos los suyos.</summary>
    public Guid? DestinatarioCentroTceId { get; private set; }

    /// <summary>Vista de las dos columnas anteriores.</summary>
    public DestinatarioDocumento? Destinatario =>
        (DestinatarioTenantTceId, DestinatarioCentroTceId) switch
        {
            (null, null) => null,
            (Guid tenant, var centro) => new DestinatarioDocumento(tenant, centro),
            _ => throw new InvalidOperationException("El Centro de destino exige un Tenant TCE.")
        };

    /// <summary>
    /// Historial: otro documento lo sustituyó y ya no cuenta. Es irreversible. Para filtrar en una consulta
    /// se usa <see cref="DocumentoOperativo"/>, que además excluye los eliminados.
    /// </summary>
    public bool EstaSustituido => SustituidoEnUtc is not null;

    /// <summary>
    /// Este documento pasa al historial porque <paramref name="nuevo"/> ocupa su lugar. <b>Nunca borra</b>:
    /// esta operación no toca el archivo, las fechas, la identidad ni las acreditaciones del sustituido, que
    /// deja de contar (<see cref="DocumentoOperativo"/>). La sustitución no puede deshacerse y el Id del sustituto es otro
    /// distinto del del sustituido: ningún camino reutiliza un Id (decisiones D5 y D8, 2026-10-03).
    ///
    /// <para>
    /// Invariantes (todas lanzan, ninguna se corrige en silencio): un documento no se sustituye a sí mismo; no
    /// se sustituye dos veces (el sustituto no puede quedar a su vez sustituido, y así tampoco hay ciclos); el
    /// sustituto y el sustituido tienen el mismo titular (los cinco propietarios), el mismo destinatario, el mismo Tipo de documento y,
    /// cuando los dos ya tienen Tenant propietario sellado, el mismo Tenant; ninguno de los dos está eliminado.
    /// </para>
    ///
    /// <para>
    /// <b>Qué no decide</b>: cuál de los dos es más reciente. Subir un documento anterior al que está en uso
    /// (D5) se expresa sustituyendo <i>el nuevo</i> por el que ya estaba: el más antiguo nace en el historial y
    /// nunca pasa a efectivo por subirlo.
    /// </para>
    ///
    /// <para>
    /// El Tenant solo se compara cuando los dos lo tienen: un documento recién creado aún no lo tiene —lo sella
    /// el interceptor al guardar—, y la barrera para ese caso es la FK compuesta
    /// <c>(TenantId, SustituidoPorDocumentoId)</c> hacia <c>(TenantId, Id)</c>, probada en PostgreSQL.
    /// </para>
    /// </summary>
    public void SustituirPor(Documento nuevo, MotivoSustitucionDocumento motivo, DateTime ahoraUtc)
    {
        ArgumentNullException.ThrowIfNull(nuevo);

        if (ReferenceEquals(nuevo, this) || nuevo.Id == Id)
            throw new ArgumentException("Un documento no puede sustituirse a sí mismo.", nameof(nuevo));
        if (!Enum.IsDefined(motivo))
            throw new ArgumentOutOfRangeException(nameof(motivo), motivo, "Motivo de sustitución desconocido.");
        if (ahoraUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("El instante de la sustitución debe estar en UTC.", nameof(ahoraUtc));

        if (EstaSustituido)
            throw new InvalidOperationException(
                "El documento ya está sustituido: la sustitución es irreversible y no se repite.");
        if (nuevo.EstaSustituido)
            throw new InvalidOperationException(
                "El documento que sustituiría ya está sustituido: no puede ocupar el lugar de otro.");
        if (EstaEliminado || nuevo.EstaEliminado)
            throw new InvalidOperationException("Un documento eliminado no sustituye ni es sustituido.");

        if (TipoDocumentoId != nuevo.TipoDocumentoId)
            throw new ArgumentException("El sustituto debe ser del mismo Tipo de documento.", nameof(nuevo));
        if (!Propietarios.SequenceEqual(nuevo.Propietarios))
            throw new ArgumentException("El sustituto debe tener el mismo titular.", nameof(nuevo));
        if (Destinatario != nuevo.Destinatario)
            throw new ArgumentException("El sustituto debe tener el mismo destinatario.", nameof(nuevo));
        if (TenantId != Guid.Empty && nuevo.TenantId != Guid.Empty && TenantId != nuevo.TenantId)
            throw new ArgumentException("El sustituto debe ser del mismo Tenant propietario.", nameof(nuevo));

        SustituidoPorDocumentoId = nuevo.Id;
        SustituidoEnUtc = ahoraUtc;
        MotivoSustitucion = motivo;
    }

    /// <summary>
    /// Un documento nuevo del mismo titular, el mismo Tipo y el mismo destinatario que este, para ocupar su lugar al renovarlo. No lo
    /// sustituye (eso lo hace <see cref="SustituirPor"/>, con el nuevo ya persistible) y no copia el archivo, la
    /// vigencia ni los comentarios: son los del documento que llega. Un sustituido no genera sustituto: la unidad
    /// viva ya tiene el suyo.
    ///
    /// <para>
    /// <paramref name="autor"/> es quien sube la versión nueva, no el de la anterior (D-12). Una versión con autor no
    /// se renueva por una sin autor (lanza): la versión nueva caería en D-12.1 y la podría validar cualquiera,
    /// también quien la subió.
    /// </para>
    /// </summary>
    public Documento NuevoDelMismoTitular(
        DateOnly fechaEmision, VigenciaDocumento vigencia, string? archivoUrl, string? comentarios,
        AutorVersionDocumento autor, Guid? idReservado = null)
    {
        ExigirNoSustituido(nameof(NuevoDelMismoTitular));
        if (SubidoPorUsuarioId is not null && !autor.EsConocido)
            throw new InvalidOperationException(
                "La versión que se renueva tiene autor: la versión nueva no puede quedarse sin autor (D-12).");
        var p = Propietarios;
        return new Documento(p[0], p[1], p[2], p[3], p[4], TipoDocumentoId, fechaEmision, vigencia, archivoUrl, comentarios, idReservado, autor, Destinatario);
    }

    private void ExigirNoSustituido(string operacion)
    {
        if (EstaSustituido)
            throw new InvalidOperationException(
                $"El documento está en el historial (lo sustituyó {SustituidoPorDocumentoId}): {operacion} no lo modifica. " +
                "El historial es inmutable; se actúa sobre el documento que lo sustituyó.");
    }

    public void AdjuntarArchivo(string archivoUrl)
    {
        ExigirNoSustituido(nameof(AdjuntarArchivo));
        if (string.IsNullOrWhiteSpace(archivoUrl))
            throw new ArgumentException("La URL del archivo no puede estar vacía.", nameof(archivoUrl));
        ArchivoUrl = archivoUrl;
    }

    public void ActualizarComentarios(string? comentarios) => Comentarios = comentarios;

    public const int HorasMinimas = 1;
    public const int HorasMaximas = 999;

    /// <summary>
    /// Horas de la formación que acredita, entero de 1 a 999, o nulo si el certificado no las dice. Solo en tipos que
    /// admiten <see cref="DatosAdicionalesDocumento.Horas"/> (catálogo aprobado el 2026-10-17: las horas salen del nombre
    /// del tipo y pasan a ser dato del documento).
    /// </summary>
    public int? Horas { get; private set; }

    /// <summary>Nivel de la formación PRL (básico o intermedio), solo en tipos que admiten <see cref="DatosAdicionalesDocumento.Nivel"/>.</summary>
    public NivelFormacionPrl? Nivel { get; private set; }

    /// <summary>
    /// El Trabajador ha renunciado al reconocimiento médico (art. 22.1 LPRL). Solo en tipos que admiten
    /// <see cref="DatosAdicionalesDocumento.Renuncia"/> (el Certificado de aptitud médica). Registra únicamente la
    /// conclusión, nunca datos de salud, y no sustituye al apto donde la vigilancia de la salud es obligatoria: por eso
    /// un documento en renuncia nunca cuenta como conforme para el cumplimiento (ver <c>CumplimientoDocumental</c>); el
    /// Gestor CAE lo ve con su estado y decide.
    /// </summary>
    public bool EsRenuncia { get; private set; }

    /// <summary>
    /// Fija los datos adicionales del documento. <paramref name="tipo"/> tiene que ser su propio tipo, y cada dato con
    /// valor tiene que estar admitido por él: un dato que el tipo no admite se rechaza en lugar de guardarse en silencio.
    /// </summary>
    public void EstablecerDatosAdicionales(TipoDocumento tipo, int? horas, NivelFormacionPrl? nivel, bool esRenuncia)
    {
        ArgumentNullException.ThrowIfNull(tipo);
        ExigirNoSustituido(nameof(EstablecerDatosAdicionales));
        if (tipo.Id != TipoDocumentoId)
            throw new ArgumentException("El tipo no es el del documento.", nameof(tipo));

        if (horas is { } h)
        {
            if (!tipo.Admite(DatosAdicionalesDocumento.Horas))
                throw new ArgumentException($"El tipo «{tipo.Nombre}» no admite horas.", nameof(horas));
            if (h is < HorasMinimas or > HorasMaximas)
                throw new ArgumentOutOfRangeException(nameof(horas), h, $"Las horas van de {HorasMinimas} a {HorasMaximas}.");
        }

        if (nivel is { } n)
        {
            if (!tipo.Admite(DatosAdicionalesDocumento.Nivel))
                throw new ArgumentException($"El tipo «{tipo.Nombre}» no admite nivel.", nameof(nivel));
            if (!Enum.IsDefined(n))
                throw new ArgumentOutOfRangeException(nameof(nivel), n, "Nivel de formación desconocido.");
        }

        if (esRenuncia && !tipo.Admite(DatosAdicionalesDocumento.Renuncia))
            throw new ArgumentException($"El tipo «{tipo.Nombre}» no admite el estado «Renuncia».", nameof(esRenuncia));

        Horas = horas;
        Nivel = nivel;
        EsRenuncia = esRenuncia;
    }

    /// <summary>
    /// Cuándo se purgó el contenido, o null si sigue completo.
    /// </summary>
    public DateTime? AnonimizadoEnUtc { get; private set; }

    public bool EstaAnonimizado => AnonimizadoEnUtc is not null;

    /// <summary>
    /// Suprime el contenido personal del documento cumplido su plazo
    /// (Project-Hydra-Negocio/tecnico/RGPD-TRATAMIENTO-DATOS.md § 5).
    ///
    /// Aquí la anonimización no es solo limpiar campos: <b>el dato personal
    /// está dentro del PDF</b> —un reconocimiento médico, un DNI escaneado—,
    /// así que suprimirlo de verdad exige borrar el archivo del
    /// almacenamiento. Esta operación solo suelta la referencia; quien la
    /// invoca es responsable de borrar el fichero, y por eso devuelve la ruta
    /// que había: sin ella, el archivo quedaría huérfano en disco y la
    /// supresión sería aparente.
    ///
    /// Lo que se conserva son las fechas y el tipo, que es lo que sostiene el
    /// histórico de cumplimiento CAE sin identificar a nadie.
    ///
    /// Idempotente: repetirlo devuelve null porque ya no hay archivo.
    /// </summary>
    public string? Anonimizar(DateTime ahoraUtc)
    {
        if (EstaAnonimizado) return null;

        var archivoAsuprimir = ArchivoUrl;

        ArchivoUrl = null;
        Comentarios = null;
        AnonimizadoEnUtc = ahoraUtc;

        return archivoAsuprimir;
    }

    public EstadoDocumento CalcularEstado(DateOnly hoy, int umbralAmbarDias, int umbralRojoDias) =>
        CalculadoraEstadoDocumento.Calcular(Vigencia, hoy, umbralAmbarDias, umbralRojoDias);
}
