using CaeManager.Application.Centros;
using CaeManager.Domain.Documentos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Centros;

/// <summary>
/// El bloqueo de acceso POR CENTRO (decisión del propietario del producto, 2026-10-03, y su corrección de la tarde) sobre la
/// función pura que lo aplica, sin base de datos: quién queda bloqueado, en qué Centros y por qué requisito, con la vigencia
/// propia y la tolerancia de cada Centro. El aislamiento entre Tenants y la carga real de datos los prueba
/// <c>CoherenciaDelBloqueoDeAccesoEntreSuperficiesTests</c> (Integración, Postgres con RLS).
/// </summary>
public class CalculoBloqueoDeAccesoDeTrabajadoresTests
{
    private static readonly DateOnly Hoy = new(2026, 10, 3);

    private static readonly Guid CentroA = Guid.NewGuid();
    private static readonly Guid CentroB = Guid.NewGuid();
    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly Guid Beto = Guid.NewGuid();
    private static readonly Guid EmpresaX = Guid.NewGuid();
    private static readonly Guid EmpresaY = Guid.NewGuid();
    private static readonly Guid TipoPss = Guid.NewGuid();
    private static readonly Guid TipoApto = Guid.NewGuid();
    private static readonly Guid TipoCertificadoSs = Guid.NewGuid();

    private static RequisitoBloqueanteDelCentro DeTrabajadorEn(Guid centro, Guid tipo, int toleranciaDias = 0, int? periodicidadMeses = null) =>
        new(centro, tipo, AmbitoAplicacion.Trabajador, new CondicionesDeAccesoDelCentro(periodicidadMeses, toleranciaDias));

    private static RequisitoBloqueanteDelCentro DeEmpresaEn(Guid centro, Guid tipo, int toleranciaDias = 0, int? periodicidadMeses = null) =>
        new(centro, tipo, AmbitoAplicacion.Empresa, new CondicionesDeAccesoDelCentro(periodicidadMeses, toleranciaDias));

    private static DocumentoParaAcceso Doc(VigenciaDocumento vigencia, DateOnly? emision = null) => new(vigencia, emision ?? Hoy.AddYears(-1));

    private static DocumentoParaBloqueo DeTrabajador(Guid trabajador, Guid tipo, VigenciaDocumento vigencia, DateOnly? emision = null) =>
        new(trabajador, null, tipo, Doc(vigencia, emision));

    private static DocumentoParaBloqueo DeEmpresa(Guid empresa, Guid tipo, VigenciaDocumento vigencia, DateOnly? emision = null) =>
        new(null, empresa, tipo, Doc(vigencia, emision));

    private static IReadOnlyList<BloqueoDeAccesoDeTrabajador> Calcular(
        IReadOnlyCollection<AsignacionParaBloqueo> asignaciones,
        IReadOnlyCollection<RequisitoBloqueanteDelCentro> requisitos,
        params DocumentoParaBloqueo[] documentos) =>
        CalculoBloqueoDeAccesoDeTrabajadores.Calcular(asignaciones, requisitos, documentos, Hoy);

    // ---------- R1: documento bloqueante de Trabajador, por Centro ----------

    [Fact]
    public void R1_un_bloqueante_de_Trabajador_ausente_bloquea_a_ese_Trabajador_en_ese_Centro()
    {
        var bloqueos = Calcular([new(CentroA, Ana, EmpresaX)], [DeTrabajadorEn(CentroA, TipoPss)]);

        var bloqueo = bloqueos.Should().ContainSingle().Subject;
        bloqueo.TrabajadorId.Should().Be(Ana);
        bloqueo.CentroId.Should().Be(CentroA);
        bloqueo.Ambito.Should().Be(AmbitoAplicacion.Trabajador);
        bloqueo.Situacion.Should().Be(SituacionDeRequisitoBloqueante.Ausente);
    }

    [Fact]
    public void Una_alta_nueva_sin_ninguna_documentacion_esta_bloqueada_sin_excepcion()
    {
        // Sustituye a la advertencia de «alta nueva» del 2026-08-16: sin documentos, bloqueado, por cada requisito del Centro.
        var bloqueos = Calcular([new(CentroA, Ana, EmpresaX)], [DeTrabajadorEn(CentroA, TipoPss), DeTrabajadorEn(CentroA, TipoApto)]);

        bloqueos.Should().HaveCount(2);
        bloqueos.Should().OnlyContain(b => b.Situacion == SituacionDeRequisitoBloqueante.Ausente);
    }

    [Fact]
    public void R1_un_bloqueante_de_Trabajador_vencido_bloquea_igual_que_el_ausente()
    {
        var bloqueos = Calcular(
            [new(CentroA, Ana, EmpresaX)], [DeTrabajadorEn(CentroA, TipoPss)],
            DeTrabajador(Ana, TipoPss, VigenciaDocumento.VenceEl(Hoy.AddDays(-1))));

        var bloqueo = bloqueos.Should().ContainSingle().Subject;
        bloqueo.Situacion.Should().Be(SituacionDeRequisitoBloqueante.Vencido);
        bloqueo.VencimientoEfectivo.Should().Be(Hoy.AddDays(-1));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(15)]
    [InlineData(30)]
    [InlineData(400)]
    public void R1_Proximo_Urgente_o_Vigente_validos_hoy_no_bloquean(int diasHastaVencer)
    {
        Calcular(
            [new(CentroA, Ana, EmpresaX)], [DeTrabajadorEn(CentroA, TipoPss)],
            DeTrabajador(Ana, TipoPss, VigenciaDocumento.VenceEl(Hoy.AddDays(diasHastaVencer))))
            .Should().BeEmpty();
    }

    [Fact]
    public void R1_Sin_confirmar_y_No_caduca_no_bloquean_se_conserva_lo_que_hacia_Mi_trabajo()
    {
        Calcular(
            [new(CentroA, Ana, EmpresaX), new(CentroA, Beto, EmpresaX)], [DeTrabajadorEn(CentroA, TipoPss)],
            DeTrabajador(Ana, TipoPss, VigenciaDocumento.SinConfirmar),
            DeTrabajador(Beto, TipoPss, VigenciaDocumento.NoCaduca))
            .Should().BeEmpty();
    }

    [Fact]
    public void R1_el_vencido_con_su_renovacion_valida_no_bloquea()
    {
        Calcular(
            [new(CentroA, Ana, EmpresaX)], [DeTrabajadorEn(CentroA, TipoPss)],
            DeTrabajador(Ana, TipoPss, VigenciaDocumento.VenceEl(Hoy.AddDays(-30))),
            DeTrabajador(Ana, TipoPss, VigenciaDocumento.VenceEl(Hoy.AddDays(335))))
            .Should().BeEmpty();
    }

    [Fact]
    public void R1_solo_el_Trabajador_sin_el_documento_queda_bloqueado_su_companero_no()
    {
        var bloqueos = Calcular(
            [new(CentroA, Ana, EmpresaX), new(CentroA, Beto, EmpresaX)], [DeTrabajadorEn(CentroA, TipoPss)],
            DeTrabajador(Beto, TipoPss, VigenciaDocumento.VenceEl(Hoy.AddDays(100))));

        bloqueos.Should().ContainSingle().Which.TrabajadorId.Should().Be(Ana);
    }

    [Fact]
    public void R1_el_requisito_del_Trabajador_es_el_que_marca_la_fila_de_su_Centro()
    {
        // PSS es bloqueante solo en el Centro A: en el B, Ana no esta bloqueada por no tenerlo.
        var bloqueos = Calcular(
            [new(CentroA, Ana, EmpresaX), new(CentroB, Ana, EmpresaX)], [DeTrabajadorEn(CentroA, TipoPss)]);

        bloqueos.Should().ContainSingle().Which.CentroId.Should().Be(CentroA);
    }

    [Fact]
    public void R1_el_mismo_documento_vale_en_un_Centro_con_tolerancia_y_bloquea_en_otro_sin_ella()
    {
        // PSS vencido hace 10 dias: el Centro A concede 15 dias, el B ninguno. Ana, asignada a los dos, solo esta bloqueada en B.
        var bloqueos = Calcular(
            [new(CentroA, Ana, EmpresaX), new(CentroB, Ana, EmpresaX)],
            [DeTrabajadorEn(CentroA, TipoPss, toleranciaDias: 15), DeTrabajadorEn(CentroB, TipoPss, toleranciaDias: 0)],
            DeTrabajador(Ana, TipoPss, VigenciaDocumento.VenceEl(Hoy.AddDays(-10))));

        var bloqueo = bloqueos.Should().ContainSingle().Subject;
        bloqueo.CentroId.Should().Be(CentroB);
        bloqueo.ToleranciaDias.Should().Be(0);
    }

    [Fact]
    public void R1_agotada_la_tolerancia_bloquea_y_lo_dice()
    {
        var bloqueos = Calcular(
            [new(CentroA, Ana, EmpresaX)], [DeTrabajadorEn(CentroA, TipoPss, toleranciaDias: 15)],
            DeTrabajador(Ana, TipoPss, VigenciaDocumento.VenceEl(Hoy.AddDays(-16))));

        var bloqueo = bloqueos.Should().ContainSingle().Subject;
        bloqueo.Situacion.Should().Be(SituacionDeRequisitoBloqueante.Vencido);
        bloqueo.ToleranciaDias.Should().Be(15, "con tolerancia mayor que 0, el vencido es un fin de tolerancia");
    }

    [Fact]
    public void R1_la_periodicidad_especial_del_Centro_solo_adelanta_el_vencimiento_del_documento()
    {
        // Formacion emitida hace 2 anos: un Centro admite 36 meses, otro 12.
        var emision = Hoy.AddYears(-2);
        IReadOnlyList<CentroDeBloqueo> Bloqueados(DateOnly vencimiento) =>
            [.. Calcular(
                    [new(CentroA, Ana, EmpresaX), new(CentroB, Ana, EmpresaX)],
                    [DeTrabajadorEn(CentroA, TipoPss, periodicidadMeses: 36), DeTrabajadorEn(CentroB, TipoPss, periodicidadMeses: 12)],
                    DeTrabajador(Ana, TipoPss, VigenciaDocumento.VenceEl(vencimiento), emision))
                .Select(b => new CentroDeBloqueo(b.CentroId, b.Situacion))];

        Bloqueados(Hoy.AddDays(30)).Should().Equal([new(CentroB, SituacionDeRequisitoBloqueante.Vencido)],
            "vigente por su fecha: solo deja de valer donde el Centro pide renovar antes");
        Bloqueados(Hoy.AddDays(-30)).Should().BeEquivalentTo(
            [new CentroDeBloqueo(CentroA, SituacionDeRequisitoBloqueante.Vencido), new(CentroB, SituacionDeRequisitoBloqueante.Vencido)],
            "vencido por su fecha: los 36 meses de un Centro no lo alargan");
    }

    private sealed record CentroDeBloqueo(Guid CentroId, SituacionDeRequisitoBloqueante Situacion);

    // ---------- R2: documento bloqueante de Empresa, por Centro ----------

    [Fact]
    public void R2_un_bloqueante_de_Empresa_ausente_bloquea_a_todos_sus_Trabajadores_del_Centro_que_lo_exige_aunque_su_documentacion_personal_este_completa()
    {
        var bloqueos = Calcular(
            [new(CentroA, Ana, EmpresaX), new(CentroA, Beto, EmpresaX)],
            [DeTrabajadorEn(CentroA, TipoPss), DeEmpresaEn(CentroA, TipoCertificadoSs)],
            DeTrabajador(Ana, TipoPss, VigenciaDocumento.VenceEl(Hoy.AddDays(200))),
            DeTrabajador(Beto, TipoPss, VigenciaDocumento.NoCaduca));

        bloqueos.Should().HaveCount(2);
        bloqueos.Select(b => b.TrabajadorId).Should().BeEquivalentTo([Ana, Beto]);
        bloqueos.Should().OnlyContain(b =>
            b.Ambito == AmbitoAplicacion.Empresa
            && b.EmpresaId == EmpresaX
            && b.TipoDocumentoId == TipoCertificadoSs
            && b.Situacion == SituacionDeRequisitoBloqueante.Ausente);
    }

    [Fact]
    public void R2_un_bloqueante_de_Empresa_vencido_bloquea_igual_que_el_ausente()
    {
        var bloqueos = Calcular(
            [new(CentroA, Ana, EmpresaX)], [DeEmpresaEn(CentroA, TipoCertificadoSs)],
            DeEmpresa(EmpresaX, TipoCertificadoSs, VigenciaDocumento.VenceEl(Hoy.AddDays(-1))));

        var bloqueo = bloqueos.Should().ContainSingle().Subject;
        bloqueo.Situacion.Should().Be(SituacionDeRequisitoBloqueante.Vencido);
        bloqueo.Ambito.Should().Be(AmbitoAplicacion.Empresa);
    }

    [Fact]
    public void R2_solo_bloquea_en_los_Centros_que_exigen_el_documento_de_Empresa()
    {
        // Corrige la R2 de #1069 («bloquea en TODOS los Centros del Tenant»): el Centro B no lo exige, Ana no esta bloqueada alli.
        var bloqueos = Calcular(
            [new(CentroA, Ana, EmpresaX), new(CentroB, Ana, EmpresaX)], [DeEmpresaEn(CentroA, TipoCertificadoSs)]);

        bloqueos.Should().ContainSingle().Which.CentroId.Should().Be(CentroA);
    }

    [Fact]
    public void R2_la_misma_Empresa_con_tolerancia_distinta_en_dos_Centros_esta_bloqueada_en_uno_y_no_en_el_otro()
    {
        // Certificado de la Seguridad Social vencido hace 10 dias: el Centro A da 15 dias de tolerancia, el B ninguna.
        var bloqueos = Calcular(
            [new(CentroA, Ana, EmpresaX), new(CentroB, Beto, EmpresaX)],
            [DeEmpresaEn(CentroA, TipoCertificadoSs, toleranciaDias: 15), DeEmpresaEn(CentroB, TipoCertificadoSs, toleranciaDias: 0)],
            DeEmpresa(EmpresaX, TipoCertificadoSs, VigenciaDocumento.VenceEl(Hoy.AddDays(-10))));

        var bloqueo = bloqueos.Should().ContainSingle().Subject;
        bloqueo.CentroId.Should().Be(CentroB);
        bloqueo.TrabajadorId.Should().Be(Beto);
    }

    [Fact]
    public void R2_agotada_la_tolerancia_se_bloquea_a_todos_los_Trabajadores_de_la_Empresa_en_ese_Centro()
    {
        var bloqueos = Calcular(
            [new(CentroA, Ana, EmpresaX), new(CentroA, Beto, EmpresaX), new(CentroB, Ana, EmpresaX)],
            [DeEmpresaEn(CentroA, TipoCertificadoSs, toleranciaDias: 15), DeEmpresaEn(CentroB, TipoCertificadoSs, toleranciaDias: 30)],
            DeEmpresa(EmpresaX, TipoCertificadoSs, VigenciaDocumento.VenceEl(Hoy.AddDays(-16))));

        bloqueos.Select(b => (b.CentroId, b.TrabajadorId)).Should().BeEquivalentTo([(CentroA, Ana), (CentroA, Beto)]);
    }

    [Fact]
    public void R2_un_bloqueante_de_Empresa_valido_hoy_no_bloquea_a_nadie()
    {
        Calcular(
            [new(CentroA, Ana, EmpresaX), new(CentroB, Beto, EmpresaX)],
            [DeEmpresaEn(CentroA, TipoCertificadoSs), DeEmpresaEn(CentroB, TipoCertificadoSs)],
            DeEmpresa(EmpresaX, TipoCertificadoSs, VigenciaDocumento.VenceEl(Hoy)))
            .Should().BeEmpty();
    }

    [Fact]
    public void R2_el_documento_de_una_Empresa_no_cumple_el_requisito_de_otra()
    {
        var bloqueos = Calcular(
            [new(CentroA, Ana, EmpresaX), new(CentroA, Beto, EmpresaY)], [DeEmpresaEn(CentroA, TipoCertificadoSs)],
            DeEmpresa(EmpresaX, TipoCertificadoSs, VigenciaDocumento.NoCaduca));

        var bloqueo = bloqueos.Should().ContainSingle().Subject;
        bloqueo.TrabajadorId.Should().Be(Beto);
        bloqueo.EmpresaId.Should().Be(EmpresaY);
    }

    [Fact]
    public void R2_un_documento_de_Trabajador_no_cumple_un_requisito_de_Empresa_aunque_sea_del_mismo_tipo()
    {
        Calcular(
                [new(CentroA, Ana, EmpresaX)], [DeEmpresaEn(CentroA, TipoCertificadoSs)],
                DeTrabajador(Ana, TipoCertificadoSs, VigenciaDocumento.NoCaduca))
            .Should().ContainSingle().Which.Ambito.Should().Be(AmbitoAplicacion.Empresa);
    }

    [Fact]
    public void R2_un_Trabajador_sin_Empresa_conocida_no_queda_bloqueado_por_un_requisito_de_Empresa()
    {
        Calcular([new(CentroA, Ana, null)], [DeEmpresaEn(CentroA, TipoCertificadoSs)]).Should().BeEmpty();
    }

    [Fact]
    public void R1_y_R2_se_suman_el_Trabajador_aparece_por_cada_requisito_que_le_bloquea()
    {
        var bloqueos = Calcular(
            [new(CentroA, Ana, EmpresaX)], [DeTrabajadorEn(CentroA, TipoPss), DeEmpresaEn(CentroA, TipoCertificadoSs)]);

        bloqueos.Select(b => (b.TipoDocumentoId, b.Ambito)).Should().BeEquivalentTo(
        [
            (TipoPss, AmbitoAplicacion.Trabajador),
            (TipoCertificadoSs, AmbitoAplicacion.Empresa)
        ]);
    }

    [Fact]
    public void Un_requisito_de_ambito_sin_sujeto_no_bloquea_a_nadie()
    {
        Calcular(
                [new(CentroA, Ana, EmpresaX)],
                [new RequisitoBloqueanteDelCentro(CentroA, TipoPss, AmbitoAplicacion.Vehiculo, new CondicionesDeAccesoDelCentro(null, 0))])
            .Should().BeEmpty();
    }

    [Fact]
    public void Sin_requisitos_bloqueantes_nadie_queda_bloqueado()
    {
        Calcular([new(CentroA, Ana, EmpresaX)], []).Should().BeEmpty();
    }

    // ---------- Evaluar: el detalle que enseñan las vistas por Trabajador ----------

    [Fact]
    public void Evaluar_devuelve_tambien_lo_que_no_bloquea_y_dice_hasta_cuando_dura_la_tolerancia()
    {
        var evaluados = CalculoBloqueoDeAccesoDeTrabajadores.Evaluar(
            [new(CentroA, Ana, EmpresaX)],
            [DeTrabajadorEn(CentroA, TipoPss, toleranciaDias: 15), DeTrabajadorEn(CentroA, TipoApto)],
            [
                DeTrabajador(Ana, TipoPss, VigenciaDocumento.VenceEl(Hoy.AddDays(-10))),
                DeTrabajador(Ana, TipoApto, VigenciaDocumento.VenceEl(Hoy.AddDays(100)))
            ],
            Hoy);

        evaluados.Should().HaveCount(2);
        var enTolerancia = evaluados.Single(e => e.TipoDocumentoId == TipoPss);
        enTolerancia.Resultado.Situacion.Should().Be(SituacionDeRequisitoBloqueante.Cumplido);
        enTolerancia.Resultado.EnToleranciaHasta.Should().Be(Hoy.AddDays(5));
        enTolerancia.ToleranciaDias.Should().Be(15);
        evaluados.Single(e => e.TipoDocumentoId == TipoApto).Resultado.EnToleranciaHasta.Should().BeNull();
    }

    // ---------- Pendiente en la plataforma CAE del Centro (decisión del propietario, 2026-10-10) ----------
    // Bloquea SOLO si el Centro marca el tipo con BloqueaAcceso (un requisito bloqueante del Centro): un RNT bloqueante
    // pendiente bloquea; una ISO opcional pendiente no bloquea a nadie.

    private static readonly Guid Carla = Guid.NewGuid();
    private static readonly Guid TipoRnt = Guid.NewGuid();
    private static readonly Guid TipoIso = Guid.NewGuid();

    private static readonly VigenciaDocumento VigenteUnAno = VigenciaDocumento.VenceEl(Hoy.AddYears(1));

    private static IReadOnlyList<RequisitoEvaluado> EvaluarConPendientes(
        IReadOnlyCollection<AsignacionParaBloqueo> asignaciones,
        IReadOnlyCollection<RequisitoBloqueanteDelCentro> requisitos,
        IReadOnlyCollection<PendienteParaBloqueo> pendientes,
        params DocumentoParaBloqueo[] documentos) =>
        CalculoBloqueoDeAccesoDeTrabajadores.Evaluar(asignaciones, requisitos, documentos, Hoy, pendientes);

    [Theory]
    [InlineData(EstadoAcreditacion.PendienteDeSubir, SituacionDeRequisitoBloqueante.PendienteDeSubirAPlataforma)]
    [InlineData(EstadoAcreditacion.Subida, SituacionDeRequisitoBloqueante.SinValidarEnPlataforma)]
    public void P1_un_pendiente_de_Trabajador_de_tipo_bloqueante_bloquea_a_ese_Trabajador_solo_en_ese_Centro(
        EstadoAcreditacion estado, SituacionDeRequisitoBloqueante esperada)
    {
        var evaluados = EvaluarConPendientes(
            [new(CentroA, Ana, EmpresaX), new(CentroA, Beto, EmpresaX), new(CentroB, Ana, EmpresaX)],
            [DeTrabajadorEn(CentroA, TipoApto, toleranciaDias: 15), DeTrabajadorEn(CentroB, TipoApto)],
            [new PendienteParaBloqueo(CentroA, Ana, null, TipoApto, estado)],
            DeTrabajador(Ana, TipoApto, VigenteUnAno), DeTrabajador(Beto, TipoApto, VigenteUnAno));

        var bloqueos = evaluados.Where(e => ReglaBloqueoDeAcceso.Bloquea(e.Resultado.Situacion)).ToList();
        var bloqueo = bloqueos.Should().ContainSingle("solo Ana en el Centro A; Beto y Ana en el Centro B tienen el documento al día").Subject;
        bloqueo.CentroId.Should().Be(CentroA);
        bloqueo.TrabajadorId.Should().Be(Ana);
        bloqueo.Ambito.Should().Be(AmbitoAplicacion.Trabajador);
        bloqueo.Resultado.Situacion.Should().Be(esperada);
        bloqueo.ToleranciaDias.Should().Be(0, "el Pendiente no tiene fecha: no le aplica tolerancia");
        evaluados.Should().HaveCount(3, "una fila por Asignación y requisito, sin filas añadidas por el pendiente");
    }

    [Fact]
    public void P2_un_pendiente_de_tipo_que_el_Centro_no_marca_bloqueante_no_bloquea_a_nadie()
    {
        // La ISO es opcional en el Centro A (sin BloqueaAcceso: no hay requisito); el RNT sí es bloqueante y está al día.
        var evaluados = EvaluarConPendientes(
            [new(CentroA, Ana, EmpresaX)],
            [DeEmpresaEn(CentroA, TipoRnt)],
            [new PendienteParaBloqueo(CentroA, null, EmpresaX, TipoIso, EstadoAcreditacion.PendienteDeSubir),
             new PendienteParaBloqueo(CentroA, Ana, null, TipoIso, EstadoAcreditacion.Subida)],
            DeEmpresa(EmpresaX, TipoRnt, VigenteUnAno));

        var unico = evaluados.Should().ContainSingle("el pendiente de un tipo no bloqueante no añade fila").Subject;
        unico.TipoDocumentoId.Should().Be(TipoRnt);
        unico.Resultado.Situacion.Should().Be(SituacionDeRequisitoBloqueante.Cumplido);
    }

    [Fact]
    public void P3_un_pendiente_de_Empresa_de_tipo_bloqueante_bloquea_a_todos_los_Trabajadores_de_esa_Empresa_en_ese_Centro()
    {
        var evaluados = EvaluarConPendientes(
            [new(CentroA, Ana, EmpresaX), new(CentroA, Beto, EmpresaX), new(CentroA, Carla, EmpresaY), new(CentroB, Ana, EmpresaX)],
            [DeEmpresaEn(CentroA, TipoRnt), DeEmpresaEn(CentroB, TipoRnt)],
            [new PendienteParaBloqueo(CentroA, null, EmpresaX, TipoRnt, EstadoAcreditacion.PendienteDeSubir)],
            DeEmpresa(EmpresaX, TipoRnt, VigenteUnAno), DeEmpresa(EmpresaY, TipoRnt, VigenteUnAno));

        var bloqueados = evaluados.Where(e => ReglaBloqueoDeAcceso.Bloquea(e.Resultado.Situacion)).ToList();
        bloqueados.Select(e => e.TrabajadorId).Should().BeEquivalentTo([Ana, Beto], "Carla es de otra Empresa; Ana en el Centro B no tiene pendiente");
        bloqueados.Should().OnlyContain(e =>
            e.CentroId == CentroA
            && e.Ambito == AmbitoAplicacion.Empresa
            && e.EmpresaId == EmpresaX
            && e.Resultado.Situacion == SituacionDeRequisitoBloqueante.PendienteDeSubirAPlataforma);
    }

    [Fact]
    public void P4_un_requisito_bloqueante_ausente_sigue_ausente_aunque_haya_un_pendiente_del_mismo_tipo()
    {
        var evaluados = EvaluarConPendientes(
            [new(CentroA, Ana, EmpresaX)],
            [DeTrabajadorEn(CentroA, TipoPss)],
            [new PendienteParaBloqueo(CentroA, Ana, null, TipoPss, EstadoAcreditacion.PendienteDeSubir)]);

        evaluados.Should().ContainSingle().Which.Resultado.Situacion.Should().Be(SituacionDeRequisitoBloqueante.Ausente);
    }

    [Fact]
    public void P5_sin_pendientes_la_evaluacion_es_la_de_siempre()
    {
        var conLista = EvaluarConPendientes(
            [new(CentroA, Ana, EmpresaX)], [DeTrabajadorEn(CentroA, TipoPss)], [],
            DeTrabajador(Ana, TipoPss, VigenteUnAno));
        var sinLista = CalculoBloqueoDeAccesoDeTrabajadores.Evaluar(
            [new(CentroA, Ana, EmpresaX)], [DeTrabajadorEn(CentroA, TipoPss)],
            [DeTrabajador(Ana, TipoPss, VigenteUnAno)], Hoy);

        conLista.Should().Equal(sinLista);
        conLista.Should().ContainSingle().Which.Resultado.Situacion.Should().Be(SituacionDeRequisitoBloqueante.Cumplido);
    }

    [Fact]
    public void P6_Calcular_lista_el_pendiente_de_tipo_bloqueante_entre_los_bloqueos_y_no_el_opcional()
    {
        var bloqueos = CalculoBloqueoDeAccesoDeTrabajadores.Calcular(
            [new(CentroA, Ana, EmpresaX)],
            [DeTrabajadorEn(CentroA, TipoApto)],
            [DeTrabajador(Ana, TipoApto, VigenteUnAno), DeTrabajador(Ana, TipoIso, VigenteUnAno)],
            Hoy,
            [new PendienteParaBloqueo(CentroA, Ana, null, TipoApto, EstadoAcreditacion.Subida),
             new PendienteParaBloqueo(CentroA, Ana, null, TipoIso, EstadoAcreditacion.Subida)]);

        var bloqueo = bloqueos.Should().ContainSingle().Subject;
        bloqueo.TipoDocumentoId.Should().Be(TipoApto);
        bloqueo.Situacion.Should().Be(SituacionDeRequisitoBloqueante.SinValidarEnPlataforma);
        bloqueo.VencimientoEfectivo.Should().Be(Hoy.AddYears(1));
    }
}
