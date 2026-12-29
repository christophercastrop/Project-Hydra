using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Trabajadores;

namespace CaeManager.Domain.Inbound.Requisitos;

/// <summary>
/// Un requisito de una <see cref="PlantillaRequisitos"/> del Tenant TCE (tarjeta 9; plan backend Inbound § 2.3): qué tipo
/// de documento propio lo acredita, a qué sujeto se pide, con qué origen, vigencia, tolerancia y bloqueo, a quién (los
/// modelos de contratación de <see cref="TiposContratacion"/>, el extranjero incluido desde el 2026-11-17) y qué
/// equivalencias acepta de un extranjero.
///
/// <para>
/// <b>Hijo del agregado.</b> Solo lo crean, editan y retiran los métodos de <see cref="PlantillaRequisitos"/>, que renuevan la
/// versión de la plantilla para que dos ediciones simultáneas se vean. No se borra: se retira con <see cref="Activo"/>, porque
/// los requerimientos y las evidencias de olas posteriores lo citan.
/// </para>
///
/// <para>
/// La resolución por capas toma los atributos aplicables al alta de cada contrato.
/// Quién es extranjero lo dice el modelo de contratación
/// del Trabajador (<see cref="TipoContratacion.Extranjero"/>), no este requisito.
/// </para>
/// </summary>
public sealed class RequisitoPlantilla : EntidadConTenant, IPropiedadesSensiblesAuditoria
{
    IReadOnlyCollection<string> IPropiedadesSensiblesAuditoria.PropiedadesSensiblesAuditoria =>
        [nameof(HistorialEdiciones)];

    private const TiposContratacion TodosAnteriorAlExtranjero =
        TiposContratacion.CuentaAjena | TiposContratacion.Autonomo | TiposContratacion.Voluntario;

    private List<string> _equivalencias = [];

    public Guid PlantillaId { get; private set; }

    /// <summary>
    /// Desde cuándo cuenta lo aceptado si pide un documento específico: lo aceptado antes no lo acredita
    /// (<see cref="RequisitoEnCapa.PideEspecificoDesdeUtc"/>, CA-16). Es cuándo se añadió a la plantilla, salvo en los que ya existían
    /// al guardarse esta fecha, que cuentan desde entonces. Editarlo no lo cambia.
    /// </summary>
    public DateTime CreadoEnUtc { get; private set; } = DateTime.UtcNow;

    /// <summary>
    /// Cuándo se añadió de verdad a la plantilla; nulo si no consta. No decide qué acredita un documento específico: eso es
    /// <see cref="CreadoEnUtc"/>.
    /// </summary>
    public DateTime? AnadidoEnUtc { get; private set; }

    /// <summary>Tipo de documento del Tenant TCE que acredita el requisito. Fijo: cambiarlo es otro requisito.</summary>
    public Guid TipoDocumentoId { get; private set; }

    /// <summary>Requisito del catálogo base que adopta, o nulo si no adopta ninguno (siempre nulo en uno propio).</summary>
    public Guid? RequisitoBaseId { get; private set; }

    public EntidadRequisito Entidad { get; private set; }

    public OrigenRequisito Origen { get; private set; }

    /// <summary>
    /// Nivel de origen (IN-05, PB-6): N1 norma, N2 convenio, N3 exigencia del Cliente empresarial o práctica. No lo elige el
    /// Gestor CAE: sale del <see cref="Origen"/> y, si adopta uno del catálogo base, del nivel de ese, y gana el más exigente.
    /// Así un requisito que adopta uno de base N1 sigue siendo N1 aunque se rotule de Actividad, y no admite «No aplica»
    /// (<see cref="ExcepcionRequisito"/>, Q-9). Nunca es N1 por defecto: N1 solo con origen legal o base N1.
    /// </summary>
    public NivelExigencia NivelOrigen { get; private set; }

    /// <summary>Base normativa citada (IN-05), texto libre corto.</summary>
    public string? BaseNormativa { get; private set; }

    /// <summary>Referencia opcional de la base normativa; solo con <see cref="BaseNormativa"/>.</summary>
    public string? ReferenciaNormativa { get; private set; }

    public ModoVigenciaRequisito ModoVigencia { get; private set; }

    /// <summary>Meses de vigencia, solo con <see cref="ModoVigenciaRequisito.Fija"/>.</summary>
    public int? VigenciaMeses { get; private set; }

    /// <summary>
    /// Días que lo vencido sigue valiendo, tal como se fijaron. Para decidir, <see cref="ToleranciaEfectiva"/>: vuelve a
    /// aplicar R-6 sobre el tipo de ese momento.
    /// </summary>
    public int? ToleranciaDias { get; private set; }

    public bool BloqueaAcceso { get; private set; }

    /// <summary>Si el requisito no acreditado bloquea el pago (IN-06); lo consume el pago condicionado (IN-33).</summary>
    public bool BloqueaPago { get; private set; }

    /// <summary>Los efectos combinados (IN-06): ninguno es <see cref="EfectoRequisito.SoloAviso"/>.</summary>
    public EfectoRequisito Efecto =>
        (BloqueaAcceso ? EfectoRequisito.BloqueaAcceso : EfectoRequisito.SoloAviso)
        | (BloqueaPago ? EfectoRequisito.BloqueaPago : EfectoRequisito.SoloAviso);

    public string? Criterio { get; private set; }

    /// <summary>Solo para el cotejo en sombra de RNT y RLC. Es independiente de vigencia y tolerancia.</summary>
    public int? MesesAtrasLiquidacionSombra { get; private set; }
    public PerfilDocumentoOficial? PerfilLiquidacionSombra { get; private set; }

    /// <summary>
    /// Nacionalidad a la que se pide el requisito. En un requisito de Trabajador ya no decide nada desde el 2026-11-17: a quién
    /// se pide lo dice solo <see cref="TiposContratacion"/>, y a un extranjero se le pide con
    /// <see cref="TiposContratacion.Extranjero"/>; la migración <c>TraduceExtranjeroAModeloDeContratacion</c> tradujo los valores
    /// guardados a la máscara. En uno de Empresa contratista sigue decidiendo (el país de la Empresa, decisión del 2026-11-14).
    /// </summary>
    public DestinatarioRequisito SePideA { get; private set; }

    /// <summary>
    /// A qué modelos de contratación del Trabajador se pide: el único criterio, también para el extranjero
    /// (<see cref="TiposContratacion.Extranjero"/>). Fuera del ámbito Trabajador es siempre <see cref="TiposContratacion.Todos"/>.
    /// </summary>
    public TiposContratacion TiposContratacion { get; private set; }

    /// <summary>
    /// Equivalencias que acepta de un extranjero (texto libre del Gestor CAE). Los ejemplos de la maqueta están rotulados
    /// «pendiente de revisión legal» (DECISION_LOG 2026-11-14); aquí no hay ninguna de serie.
    /// </summary>
    public IReadOnlyList<string> Equivalencias => _equivalencias.AsReadOnly();

    public AmbitoDocumentoRequisito AmbitoDocumento { get; private set; }

    public bool Activo { get; private set; } = true;

    [System.Text.Json.Serialization.JsonIgnore]
    public HistorialRequisito HistorialEdiciones { get; private set; } = HistorialRequisito.Vacio;

    /// <summary>Versión de plantilla que pidió conservar los atributos para las altas anteriores.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Guid? VersionSoloAltasPosteriores { get; private set; }

    /// <summary>Última edición que abrió una revisión del criterio para los contratos existentes.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Guid? VersionTambienExistentes { get; private set; }

    private RequisitoPlantilla()
    {
    }

    internal RequisitoPlantilla(PlantillaRequisitos plantilla, TipoDocumento tipo, RequisitoBase? requisitoBase, AtributosRequisito atributos)
    {
        AnadidoEnUtc = CreadoEnUtc;
        PlantillaId = plantilla.Id;
        TipoDocumentoId = tipo.Id;
        Entidad = EntidadDe(tipo);
        Aplicar(plantilla, tipo, requisitoBase, atributos, adopta: true);
    }

    /// <summary>
    /// La tolerancia que cuenta hoy: la fijada, salvo que el tipo ya no la admita (R-6, <see cref="ReglaToleranciaRequisito"/>),
    /// en cuyo caso es 0. El tipo tiene que ser el de este requisito.
    /// </summary>
    public int ToleranciaEfectiva(TipoDocumento tipo)
    {
        ArgumentNullException.ThrowIfNull(tipo);
        if (tipo.Id != TipoDocumentoId)
            throw new ArgumentException("El tipo de documento no es el de este requisito.", nameof(tipo));
        return ToleranciaDias is { } dias && ReglaToleranciaRequisito.AdmiteTolerancia(tipo) ? dias : 0;
    }

    internal void Editar(PlantillaRequisitos plantilla, TipoDocumento tipo, RequisitoBase? requisitoBase, AtributosRequisito atributos)
    {
        if (!Activo)
            throw new InvalidOperationException("Un requisito retirado no se edita: se añade otro.");
        if (tipo.Id != TipoDocumentoId)
            throw new ArgumentException("El tipo de documento de un requisito no cambia: se añade otro requisito.", nameof(tipo));
        // Uno propio nació sin catálogo ni norma detrás: editarlo no lo convierte en obligación legal, de convenio ni de
        // Actividad («llamar ley a una práctica del sector»).
        if (Origen == OrigenRequisito.PropioTenant && atributos?.Origen != OrigenRequisito.PropioTenant)
            throw new ArgumentException("Un requisito propio del Tenant TCE conserva su origen.", nameof(atributos));
        // El requisito de base que adopta, como el tipo, no cambia al editar: omitirlo desadoptaría en silencio y dejaría
        // subir el origen sin la guarda de nivel. Adoptar otro, o ninguno, es otro requisito.
        if (requisitoBase?.Id != RequisitoBaseId)
            throw new ArgumentException("El requisito de base que adopta no cambia al editar: se añade otro requisito.", nameof(requisitoBase));
        Aplicar(plantilla, tipo, requisitoBase, atributos, adopta: false);
    }

    internal void Retirar()
    {
        if (NivelOrigen == NivelExigencia.N1)
            throw new InvalidOperationException("No se puede retirar un requisito N1.");
        Activo = false;
    }

    internal bool EditarConHistorial(PlantillaRequisitos plantilla, TipoDocumento tipo,
        RequisitoBase? requisitoBase, AtributosRequisito atributos, bool tambienExistentes)
    {
        var propuesta = (RequisitoPlantilla)MemberwiseClone();
        propuesta.Editar(plantilla, tipo, requisitoBase, atributos);
        if (propuesta.NivelOrigen != NivelOrigen)
            throw new InvalidOperationException("El nivel de origen es común a los ajustes y excepciones de los contratos existentes.");

        // Extender sin cambiar la fila actual también sustituye versiones anteriores. A igual
        // corte solo la primera revisión del grupo puede regir para algún contrato.
        if (tambienExistentes && NivelOrigen == NivelExigencia.N1)
        {
            var revisiones = HistorialEdiciones.Revisiones;
            for (var i = revisiones.Length - 1; i >= 0 && !revisiones[i].TambienExistentes; --i)
            {
                if (i > 0 && !revisiones[i - 1].TambienExistentes
                    && revisiones[i - 1].HastaAltaInclusive == revisiones[i].HastaAltaInclusive)
                    continue;
                ConAtributosAnteriores(revisiones[i]).ExigirConservarN1(propuesta);
            }
        }

        // Comparar valores ya normalizados. La igualdad de ImmutableArray solo compara la referencia.
        var antes = RevisionRequisito.AntesDeEditar(this, 0, false);
        var despues = RevisionRequisito.AntesDeEditar(propuesta, 0, false);
        if (antes.Equivalencias.SequenceEqual(despues.Equivalencias)
            && antes == (despues with { Equivalencias = antes.Equivalencias }))
        {
            // Extender a las altas anteriores el criterio vigente para altas nuevas sí cambia su cobertura.
            return tambienExistentes && HistorialEdiciones.Revisiones.LastOrDefault() is { TambienExistentes: false };
        }

        AplicarRevision(despues);
        return true;
    }

    internal void MarcarEdicionSoloAltasPosteriores(Guid version) => VersionSoloAltasPosteriores = version;
    internal void MarcarEdicionTambienExistentes(Guid version) => VersionTambienExistentes = version;

    // Proyección de lectura. Conserva la identidad y el estado de retirada actual. Nunca se adjunta
    // al agregado ni se vuelve a normalizar contra una versión posterior del catálogo de base.
    internal RequisitoPlantilla ConAtributosAnteriores(RevisionRequisito anterior)
    {
        var copia = (RequisitoPlantilla)MemberwiseClone();
        copia.AplicarRevision(anterior);
        return copia;
    }

    private void AplicarRevision(RevisionRequisito anterior)
    {
        Origen = anterior.Origen;
        NivelOrigen = anterior.NivelOrigen;
        BaseNormativa = anterior.BaseNormativa;
        ReferenciaNormativa = anterior.ReferenciaNormativa;
        ModoVigencia = anterior.ModoVigencia;
        VigenciaMeses = anterior.VigenciaMeses;
        ToleranciaDias = anterior.ToleranciaDias;
        BloqueaAcceso = anterior.BloqueaAcceso;
        BloqueaPago = anterior.BloqueaPago;
        Criterio = anterior.Criterio;
        MesesAtrasLiquidacionSombra = anterior.MesesAtrasLiquidacionSombra;
        PerfilLiquidacionSombra = anterior.PerfilLiquidacionSombra;
        SePideA = anterior.SePideA;
        TiposContratacion = anterior.TiposContratacion;
        _equivalencias = [.. anterior.Equivalencias];
        AmbitoDocumento = anterior.AmbitoDocumento;
    }

    internal static EntidadRequisito EntidadDe(TipoDocumento tipo) => tipo.AmbitoAplicacion switch
    {
        AmbitoAplicacion.Empresa => EntidadRequisito.Empresa,
        AmbitoAplicacion.Trabajador => EntidadRequisito.Trabajador,
        AmbitoAplicacion.Vehiculo => EntidadRequisito.VehiculoOMaquina,
        _ => throw new ArgumentException(
            "Un requisito de contrato de acceso se pide a la Empresa contratista, a un Trabajador o a un vehículo o máquina.",
            nameof(tipo)),
    };

    private void Aplicar(
        PlantillaRequisitos plantilla, TipoDocumento tipo, RequisitoBase? requisitoBase, AtributosRequisito atributos, bool adopta)
    {
        ArgumentNullException.ThrowIfNull(atributos);
        if (tipo.Archivado)
            throw new InvalidOperationException("Un tipo de documento archivado no se pide en una plantilla: se pide su sustituto.");

        var origen = ReglasCatalogoBase.ValidarEnum(atributos.Origen, nameof(atributos.Origen));
        ValidarOrigen(plantilla, origen, requisitoBase, adopta);

        var modo = ReglasCatalogoBase.ValidarEnum(atributos.ModoVigencia, nameof(atributos.ModoVigencia));
        if ((modo == ModoVigenciaRequisito.Fija) != atributos.VigenciaMeses.HasValue)
            throw new ArgumentException("La vigencia en meses se indica si y solo si la vigencia es fija.", nameof(atributos.VigenciaMeses));
        if (atributos.VigenciaMeses is < 1 or > AtributosRequisito.VigenciaMaximaMeses)
            throw new ArgumentOutOfRangeException(nameof(atributos.VigenciaMeses), atributos.VigenciaMeses,
                $"La vigencia va de 1 a {AtributosRequisito.VigenciaMaximaMeses} meses.");

        var tolerancia = atributos.ToleranciaDias is 0 ? null : atributos.ToleranciaDias;
        if (tolerancia is { } dias)
        {
            if (dias is < 0 or > AtributosRequisito.ToleranciaMaximaDias)
                throw new ArgumentOutOfRangeException(nameof(atributos.ToleranciaDias), dias,
                    $"La tolerancia va de 0 a {AtributosRequisito.ToleranciaMaximaDias} días.");
            if (modo == ModoVigenciaRequisito.SinVencimiento)
                throw new ArgumentException("Un requisito sin vencimiento no tiene tolerancia.", nameof(atributos.ToleranciaDias));
            if (!ReglaToleranciaRequisito.AdmiteTolerancia(tipo))
                throw new InvalidOperationException(
                    "La aptitud médica, la formación obligatoria y los seguros nunca tienen tolerancia (R-6), y un tipo sin grupo tampoco.");
        }

        var criterio = string.IsNullOrWhiteSpace(atributos.Criterio) ? null : atributos.Criterio.Trim();
        if (criterio?.Length > AtributosRequisito.LongitudMaximaCriterio)
            throw new ArgumentException($"El criterio tiene como máximo {AtributosRequisito.LongitudMaximaCriterio} caracteres.", nameof(atributos.Criterio));

        var entidad = EntidadDe(tipo);
        if (plantilla.Tipo == TipoPlantillaRequisitos.PorPuesto && entidad != EntidadRequisito.Trabajador)
            throw new InvalidOperationException("Una plantilla por puesto solo admite requisitos de Trabajador.");
        // Se valida y conserva SePideA para ambos sujetos. Solo filtra por país a la Empresa contratista.
        // Para el Trabajador decide la modalidad de contratación (decisión del 2026-11-17).
        var sePideA = ReglasCatalogoBase.ValidarEnum(atributos.SePideA, nameof(atributos.SePideA));
        if (entidad == EntidadRequisito.VehiculoOMaquina && sePideA != DestinatarioRequisito.Todos)
            throw new ArgumentException("Un vehículo o máquina no es nacional ni extranjero: se pide a todos.", nameof(atributos.SePideA));

        var contratacion = atributos.TiposContratacion & TiposContratacion.Todos;
        if (contratacion != atributos.TiposContratacion || contratacion == TiposContratacion.Ninguno)
            throw new ArgumentException("Marca al menos un tipo de contratación conocido.", nameof(atributos.TiposContratacion));
        // La migración TraduceExtranjeroAModeloDeContratacion no toca la máscara de Empresa ni de vehículo o máquina: su 7
        // (el Todos anterior al Extranjero) sigue valiendo como Todos, porque la máscara no acota esas entidades.
        if (entidad != EntidadRequisito.Trabajador && contratacion != TiposContratacion.Todos && contratacion != TodosAnteriorAlExtranjero)
            throw new ArgumentException("El tipo de contratación solo acota requisitos de Trabajador.", nameof(atributos.TiposContratacion));

        var equivalencias = NormalizarEquivalencias(atributos.Equivalencias);
        if (equivalencias.Count > 0 && sePideA == DestinatarioRequisito.Nacionales)
            throw new ArgumentException("Un requisito que solo se pide a nacionales no tiene equivalencias de extranjero.", nameof(atributos.Equivalencias));

        var baseNormativa = string.IsNullOrWhiteSpace(atributos.BaseNormativa) ? null : atributos.BaseNormativa.Trim();
        var referencia = string.IsNullOrWhiteSpace(atributos.ReferenciaNormativa) ? null : atributos.ReferenciaNormativa.Trim();
        if (atributos.RetirarBaseNormativa && (baseNormativa is not null || referencia is not null))
            throw new ArgumentException("No se puede retirar la base normativa y aportar otra en la misma edición.",
                nameof(atributos.RetirarBaseNormativa));
        if (!atributos.RetirarBaseNormativa && baseNormativa is null && referencia is null)
        {
            baseNormativa = BaseNormativa;
            referencia = ReferenciaNormativa;
        }
        if (baseNormativa?.Length > AtributosRequisito.LongitudMaximaBaseNormativa)
            throw new ArgumentException(
                $"La base normativa tiene como máximo {AtributosRequisito.LongitudMaximaBaseNormativa} caracteres.", nameof(atributos.BaseNormativa));
        if (referencia?.Length > AtributosRequisito.LongitudMaximaReferenciaNormativa)
            throw new ArgumentException(
                $"La referencia tiene como máximo {AtributosRequisito.LongitudMaximaReferenciaNormativa} caracteres.", nameof(atributos.ReferenciaNormativa));
        if (referencia is not null && baseNormativa is null)
            throw new ArgumentException("Una referencia normativa acompaña a una base normativa citada.", nameof(atributos.ReferenciaNormativa));

        var ambito = ReglasCatalogoBase.ValidarEnum(atributos.AmbitoDocumento, nameof(atributos.AmbitoDocumento));
        // Lo aceptado cuenta desde que se añade un requisito específico (RequisitoEnCapa.PideEspecificoDesdeUtc): si uno ya añadido
        // cambiara a específico, contaría lo aceptado cuando pedía otro documento.
        if (ambito != AmbitoDocumentoRequisito.GeneralTec && (adopta
                ? ambito == AmbitoDocumentoRequisito.EspecificoCentro && plantilla.Tipo != TipoPlantillaRequisitos.DeCentro
                : ambito != AmbitoDocumento))
            throw new ArgumentException(adopta
                ? "Un documento solo para un Centro se pide en la plantilla de ese Centro."
                : "Un requisito ya añadido conserva su ámbito o pasa a general: para pedir uno específico se añade otro requisito.",
                nameof(atributos.AmbitoDocumento));

        var mesesAtras = atributos.PeriodoLiquidacionSombra is { } cambio ? cambio.MesesAtras : MesesAtrasLiquidacionSombra;
        if (mesesAtras is < 0 or > AtributosRequisito.VigenciaMaximaMeses)
            throw new ArgumentException("Revisa el número de meses atrás del periodo de liquidación.", nameof(atributos.PeriodoLiquidacionSombra));
        var perfil = mesesAtras.HasValue ? atributos.PeriodoLiquidacionSombra?.Perfil ?? PerfilLiquidacionSombra : null;
        if (mesesAtras.HasValue && (Entidad != EntidadRequisito.Empresa || ambito != AmbitoDocumentoRequisito.GeneralTec
            || perfil is not (PerfilDocumentoOficial.Rnt or PerfilDocumentoOficial.Rlc)
            || atributos.PeriodoLiquidacionSombra is not null && tipo.PerfilDocumentoOficial != perfil))
            throw new ArgumentException("El periodo de liquidación solo se configura para RNT o RLC de Empresa de ámbito general del Tenant TEC.",
                nameof(atributos.PeriodoLiquidacionSombra));

        // Se comprueba también al copiar y al editar una fila antigua que solo avisaba.
        var nivel = NivelDe(origen, requisitoBase);
        if (!adopta && NivelOrigen == NivelExigencia.N1 && nivel != NivelExigencia.N1)
            throw new InvalidOperationException("Un requisito N1 conserva su nivel.");
        if (nivel == NivelExigencia.N1 && !atributos.BloqueaAcceso)
            throw new InvalidOperationException("Lo que exige la ley no deja de ser obligatorio.");

        if (nivel == NivelExigencia.N1)
        {
            var propuesta = new AtributosInclusionRequisito(modo, atributos.VigenciaMeses, tolerancia,
                atributos.BloqueaAcceso, contratacion, atributos.BloqueaPago ?? BloqueaPago, criterio, ambito);
            if (!adopta && NivelOrigen == NivelExigencia.N1)
                ExigirConservarN1(propuesta, sePideA);
            if (adopta && requisitoBase is not null)
                foreach (var anterior in plantilla.Requisitos.Where(r => r.Activo && r.NivelOrigen == NivelExigencia.N1
                    && r.RequisitoBaseId == requisitoBase.Id && r.Entidad == entidad))
                    anterior.ExigirConservarN1(propuesta, sePideA);
        }

        RequisitoBaseId = requisitoBase?.Id;
        Origen = origen;
        NivelOrigen = nivel;
        BaseNormativa = baseNormativa;
        ReferenciaNormativa = referencia;
        BloqueaPago = atributos.BloqueaPago ?? BloqueaPago;
        ModoVigencia = modo;
        VigenciaMeses = atributos.VigenciaMeses;
        ToleranciaDias = tolerancia;
        BloqueaAcceso = atributos.BloqueaAcceso;
        Criterio = criterio;
        MesesAtrasLiquidacionSombra = mesesAtras;
        PerfilLiquidacionSombra = perfil;
        SePideA = sePideA;
        TiposContratacion = contratacion;
        _equivalencias = equivalencias;
        AmbitoDocumento = ambito;
    }

    private void ExigirConservarN1(RequisitoPlantilla propuesta) =>
        ExigirConservarN1(new AtributosInclusionRequisito(propuesta.ModoVigencia, propuesta.VigenciaMeses,
            propuesta.ToleranciaDias, propuesta.BloqueaAcceso, propuesta.TiposContratacion, propuesta.BloqueaPago,
            propuesta.Criterio, propuesta.AmbitoDocumento), propuesta.SePideA);

    private void ExigirConservarN1(AtributosInclusionRequisito propuesta, DestinatarioRequisito destinatarios)
    {
        if (!ConservaExigenciaN1(propuesta)
            || Entidad == EntidadRequisito.Empresa && destinatarios != DestinatarioRequisito.Todos && destinatarios != SePideA)
            throw new InvalidOperationException("Un requisito N1 solo se puede mantener o endurecer.");
    }

    /// <summary>Una inclusión por contrato se pide a la Empresa con independencia de su país.</summary>
    public bool ConservaExigenciaN1(AtributosInclusionRequisito propuesta) =>
        propuesta.BloqueaAcceso && (!BloqueaPago || propuesta.BloqueaPago)
        && (Entidad != EntidadRequisito.Trabajador || (propuesta.TiposContratacion & TiposContratacion) == TiposContratacion)
        && (AmbitoDocumento == AmbitoDocumentoRequisito.GeneralTec || propuesta.AmbitoDocumento == AmbitoDocumento)
        && (propuesta.ToleranciaDias ?? 0) <= (ToleranciaDias ?? 0)
        && new VigenciaNivel(propuesta.ModoVigencia, propuesta.VigenciaMeses)
            .AlMenosTanExigenteQue(new VigenciaNivel(ModoVigencia, VigenciaMeses));

    /// <summary>
    /// El origen dice con qué autoridad se pide, y está prohibido exagerarlo («llamar ley a una práctica del sector», ver
    /// <see cref="NaturalezaJuridica"/>): un requisito que adopta uno de base no sube su nivel, uno propio no adopta ninguno
    /// y una exigencia del Cliente empresarial es siempre N3 (D-15).
    /// </summary>
    /// <param name="adopta">
    /// True al añadir el requisito. Solo entonces se exige que el de base siga activo: si Plataforma lo retira después, el
    /// Tenant TCE sigue pudiendo editar el criterio o la vigencia del que ya adoptó, en vez de quedar bloqueado.
    /// </param>
    private static void ValidarOrigen(PlantillaRequisitos plantilla, OrigenRequisito origen, RequisitoBase? requisitoBase, bool adopta)
    {
        if (plantilla.Tipo == TipoPlantillaRequisitos.ExigenciasClienteEmpresarial && origen != OrigenRequisito.ExigenciaN3)
            throw new ArgumentException("En la plantilla de exigencias del Cliente empresarial todo requisito es una exigencia N3.", nameof(origen));

        // Sin base del catálogo revisado por el técnico habilitado (CA-3, CA-7) no hay norma, convenio ni práctica de
        // Actividad que respalde el requisito: es propio del Tenant TCE o exigencia del Cliente empresarial (CA-6;
        // DECISION_LOG 2026-11-15, D2 de B-14). Como se aplica al añadir y al editar, retirar un requisito propio y
        // volver a añadir su tipo no lo convierte en legal.
        if (requisitoBase is null)
        {
            if (origen is not (OrigenRequisito.PropioTenant or OrigenRequisito.ExigenciaN3))
                throw new ArgumentException(
                    "Un requisito legal, de convenio o de Actividad adopta uno del catálogo base: sin él es propio del Tenant TCE " +
                    "o exigencia del Cliente empresarial.", nameof(origen));
            return;
        }

        if (adopta && !requisitoBase.Activo)
            throw new InvalidOperationException("Un requisito retirado del catálogo base no se adopta.");
        if (origen == OrigenRequisito.PropioTenant)
            throw new ArgumentException("Un requisito propio del Tenant TCE no adopta uno del catálogo base.", nameof(origen));

        var exagera = (requisitoBase.Nivel, origen) switch
        {
            (NivelExigencia.N3, OrigenRequisito.LegalN1 or OrigenRequisito.Convenio) => true,
            (NivelExigencia.N2, OrigenRequisito.LegalN1) => true,
            _ => false,
        };
        if (exagera)
            throw new ArgumentException(
                $"El requisito de base es {requisitoBase.Nivel}: no se presenta con un origen de nivel superior.", nameof(origen));
    }

    /// <summary>
    /// El nivel de origen (IN-05): el del origen declarado (legal N1, convenio N2, el resto N3) o el del requisito de base que
    /// adopta, el más exigente de los dos. La migración <c>AnadeEsquemaRequisitosOla1</c> rellena con la misma regla, y su
    /// disparador la aplica al INSERT de la ranura anterior del relevo, que llega sin el nivel.
    /// </summary>
    internal static NivelExigencia NivelDe(OrigenRequisito origen, RequisitoBase? requisitoBase)
    {
        var porOrigen = origen switch
        {
            OrigenRequisito.LegalN1 => NivelExigencia.N1,
            OrigenRequisito.Convenio => NivelExigencia.N2,
            _ => NivelExigencia.N3,
        };
        return requisitoBase is not null && requisitoBase.Nivel < porOrigen ? requisitoBase.Nivel : porOrigen;
    }

    private static List<string> NormalizarEquivalencias(IReadOnlyList<string>? equivalencias)
    {
        var lista = (equivalencias ?? [])
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => e.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (lista.Count > AtributosRequisito.MaximoEquivalencias)
            throw new ArgumentException($"Como mucho {AtributosRequisito.MaximoEquivalencias} equivalencias.", nameof(equivalencias));
        if (lista.Any(e => e.Length > AtributosRequisito.LongitudMaximaEquivalencia))
            throw new ArgumentException(
                $"Cada equivalencia tiene como máximo {AtributosRequisito.LongitudMaximaEquivalencia} caracteres.", nameof(equivalencias));
        return lista;
    }
}
