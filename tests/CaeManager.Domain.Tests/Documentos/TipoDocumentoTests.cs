using CaeManager.Domain.Documentos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Documentos;

public class TipoDocumentoTests
{
    [Theory]
    [InlineData(AmbitoAplicacion.Trabajador)]
    [InlineData(AmbitoAplicacion.Cliente)]
    [InlineData(AmbitoAplicacion.Empresa)]
    [InlineData(AmbitoAplicacion.Vehiculo)]
    public void Crea_un_tipo_de_documento_con_el_ambito_indicado(AmbitoAplicacion ambito)
    {
        var tipo = new TipoDocumento("RLC", null, aplicaVencimientoAutomatico: false, orden: 1, ambito);

        tipo.AmbitoAplicacion.Should().Be(ambito);
    }

    [Fact]
    public void Actualizar_no_permite_cambiar_el_ambito()
    {
        var tipo = new TipoDocumento("RLC", null, aplicaVencimientoAutomatico: false, orden: 1, AmbitoAplicacion.Cliente);

        tipo.Actualizar("RLC", null, aplicaVencimientoAutomatico: false, orden: 2,
            requerido: RequisitoDocumental.No, naturaleza: NaturalezaJuridica.RequisitoCliente, notas: null,
            descripcion: null, criteriosValidacion: null, seSolicitaA: null, observaciones: null);

        tipo.AmbitoAplicacion.Should().Be(AmbitoAplicacion.Cliente);
    }

    [Fact]
    public void Requerido_y_naturaleza_nacen_en_el_valor_mas_prudente_y_se_pueden_actualizar()
    {
        var tipo = new TipoDocumento("RLC", null, aplicaVencimientoAutomatico: false, orden: 1, AmbitoAplicacion.Empresa);

        tipo.Requerido.Should().Be(RequisitoDocumental.No);
        tipo.Naturaleza.Should().Be(NaturalezaJuridica.RequisitoCliente,
            "un tipo recién creado no puede presumir una obligación legal ni una práctica del sector que nadie ha verificado");

        tipo.Actualizar("RLC", null, aplicaVencimientoAutomatico: false, orden: 1,
            requerido: RequisitoDocumental.Si, naturaleza: NaturalezaJuridica.PracticaSector, notas: null,
            descripcion: null, criteriosValidacion: null, seSolicitaA: null, observaciones: null);

        tipo.Requerido.Should().Be(RequisitoDocumental.Si);
        tipo.Naturaleza.Should().Be(NaturalezaJuridica.PracticaSector);
    }

    /// <summary>
    /// Los dos ejes son <b>independientes</b>: ese es todo el motivo de partir
    /// el booleano. Un documento puede pedirse siempre sin que ninguna norma
    /// lo exija —el registro de entrega de EPI, el seguro de RC— y hay que
    /// poder expresarlo sin llamarlo ley.
    /// </summary>
    [Theory]
    [InlineData(NaturalezaJuridica.ObligacionLegal)]
    [InlineData(NaturalezaJuridica.PracticaSector)]
    [InlineData(NaturalezaJuridica.RequisitoCliente)]
    public void Un_documento_requerido_puede_tener_cualquier_naturaleza(NaturalezaJuridica naturaleza)
    {
        var tipo = new TipoDocumento("Entrega de EPI", null, aplicaVencimientoAutomatico: false, orden: 1,
            AmbitoAplicacion.Trabajador, RequisitoDocumental.Si, naturaleza);

        tipo.Requerido.Should().Be(RequisitoDocumental.Si);
        tipo.Naturaleza.Should().Be(naturaleza);
        tipo.CuentaParaCumplimiento.Should().BeTrue();
    }

    /// <summary>
    /// La decisión más consecuente de T1: <b>lo condicional no cuenta</b>
    /// mientras no exista la maquinaria que evalúa la condición. Contarlo
    /// pondría en rojo a toda empresa industrial que no pisa una obra —un
    /// falso positivo sistemático— y lo haría en silencio.
    /// </summary>
    [Theory]
    [InlineData(RequisitoDocumental.No, false)]
    [InlineData(RequisitoDocumental.Si, true)]
    [InlineData(RequisitoDocumental.Condicional, false)]
    public void Solo_lo_requerido_cuenta_para_el_cumplimiento(RequisitoDocumental requerido, bool esperado)
    {
        var tipo = new TipoDocumento("REA", null, aplicaVencimientoAutomatico: false, orden: 1,
            AmbitoAplicacion.Empresa, requerido, NaturalezaJuridica.ObligacionCondicionada);

        tipo.CuentaParaCumplimiento.Should().Be(esperado);
    }

    [Fact]
    public void VerificacionIaActiva_empieza_desactivada_y_se_puede_alternar()
    {
        var tipo = new TipoDocumento("Apto médico", 12, aplicaVencimientoAutomatico: true, orden: 1, AmbitoAplicacion.Trabajador);

        tipo.VerificacionIaActiva.Should().BeFalse();

        tipo.EstablecerVerificacionIaActiva(true);

        tipo.VerificacionIaActiva.Should().BeTrue();
    }

    /// <summary>
    /// DEC-34/36 (REC-132): un tipo creado sin especificar sensibilidad tiene
    /// que nacer en el valor <b>más protector</b>, no en el ordinal 0
    /// implícito del enum — perder en silencio si un tipo nuevo revela salud
    /// es justo el fallo que el valor por defecto existe para impedir.
    /// </summary>
    [Fact]
    public void Sensibilidad_nace_en_el_valor_mas_protector_cuando_no_se_especifica()
    {
        var tipo = new TipoDocumento("Tipo nuevo sin clasificar", null, aplicaVencimientoAutomatico: false, orden: 1, AmbitoAplicacion.Trabajador);

        tipo.Sensibilidad.Should().Be(SensibilidadDocumental.CategoriaEspecialSalud,
            "un tipo sin clasificación propuesta todavía no puede presumir que NO revela salud");
        tipo.RevelaSalud.Should().BeTrue();
    }

    [Fact]
    public void La_lectura_IA_nace_apagada_en_un_tipo_de_salud_y_la_enciende_el_Tenant_propietario()
    {
        var aptitud = new TipoDocumento("Certificado de aptitud médica", 12, true, 1, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.CategoriaEspecialSalud);

        aptitud.LecturaIaActiva.Should().BeFalse("DPA 16.4: apagada salvo que el Tenant propietario la active");

        aptitud.EstablecerLecturaIaActiva(true);

        aptitud.LecturaIaActiva.Should().BeTrue();
    }

    [Fact]
    public void La_lectura_IA_nace_apagada_en_un_tipo_sin_clasificar()
    {
        var sinClasificar = new TipoDocumento("Tipo nuevo", 12, true, 1, AmbitoAplicacion.Trabajador);

        sinClasificar.LecturaIaActiva.Should().BeFalse("sin clasificar cuenta como salud, la lectura más protectora");
    }

    [Theory]
    [InlineData(SensibilidadDocumental.SinDatosPersonales)]
    [InlineData(SensibilidadDocumental.DatosPersonales)]
    public void La_lectura_IA_nace_activa_en_un_tipo_que_no_revela_salud(SensibilidadDocumental sensibilidad)
    {
        var tipo = new TipoDocumento("Formación", 12, true, 1, AmbitoAplicacion.Trabajador, sensibilidad: sensibilidad);

        tipo.LecturaIaActiva.Should().BeTrue();
    }

    [Fact]
    public void Sensibilidad_se_puede_especificar_explicitamente_al_crear()
    {
        var tipo = new TipoDocumento("RLC", null, aplicaVencimientoAutomatico: false, orden: 1, AmbitoAplicacion.Empresa,
            sensibilidad: SensibilidadDocumental.SinDatosPersonales);

        tipo.Sensibilidad.Should().Be(SensibilidadDocumental.SinDatosPersonales);
        tipo.RevelaSalud.Should().BeFalse();
    }

    /// <summary>
    /// <see cref="TipoDocumento.RevelaSalud"/> es el punto único que REC-036 y
    /// REC-099 deben consultar: solo la categoría especial de salud cuenta,
    /// nunca dato personal ordinario.
    /// </summary>
    [Theory]
    [InlineData(SensibilidadDocumental.SinDatosPersonales, false)]
    [InlineData(SensibilidadDocumental.DatosPersonales, false)]
    [InlineData(SensibilidadDocumental.CategoriaEspecialSalud, true)]
    public void RevelaSalud_solo_es_verdadero_para_la_categoria_especial(SensibilidadDocumental sensibilidad, bool esperado)
    {
        var tipo = new TipoDocumento("Certificado de aptitud médica", 12, aplicaVencimientoAutomatico: true, orden: 1,
            AmbitoAplicacion.Trabajador, sensibilidad: sensibilidad);

        tipo.RevelaSalud.Should().Be(esperado);
    }

    [Fact]
    public void Aliases_empieza_vacio()
    {
        var tipo = new TipoDocumento("Relación Nominal de Trabajadores", null, aplicaVencimientoAutomatico: false, orden: 1, AmbitoAplicacion.Empresa);

        tipo.Aliases.Should().BeEmpty();
    }

    [Fact]
    public void EstablecerAliases_guarda_los_alias_normalizados()
    {
        var tipo = new TipoDocumento("Relación Nominal de Trabajadores", null, aplicaVencimientoAutomatico: false, orden: 1, AmbitoAplicacion.Empresa);

        tipo.EstablecerAliases(["  TC2  ", "RNT"]);

        tipo.Aliases.Select(a => a.Texto).Should().BeEquivalentTo(["TC2", "RNT"]);
    }

    [Fact]
    public void EstablecerAliases_colapsa_duplicados_sin_distinguir_mayusculas()
    {
        var tipo = new TipoDocumento("Relación Nominal de Trabajadores", null, aplicaVencimientoAutomatico: false, orden: 1, AmbitoAplicacion.Empresa);

        tipo.EstablecerAliases(["TC2", "tc2", " TC2 "]);

        tipo.Aliases.Should().ContainSingle().Which.Texto.Should().Be("TC2");
    }

    [Fact]
    public void EstablecerAliases_ignora_entradas_vacias()
    {
        var tipo = new TipoDocumento("Relación Nominal de Trabajadores", null, aplicaVencimientoAutomatico: false, orden: 1, AmbitoAplicacion.Empresa);

        tipo.EstablecerAliases(["TC2", "", "   "]);

        tipo.Aliases.Should().ContainSingle().Which.Texto.Should().Be("TC2");
    }

    [Fact]
    public void EstablecerAliases_reemplaza_el_conjunto_completo()
    {
        var tipo = new TipoDocumento("Relación Nominal de Trabajadores", null, aplicaVencimientoAutomatico: false, orden: 1, AmbitoAplicacion.Empresa);
        tipo.EstablecerAliases(["TC2"]);

        tipo.EstablecerAliases(["RNT"]);

        tipo.Aliases.Select(a => a.Texto).Should().BeEquivalentTo(["RNT"]);
    }

    [Fact]
    public void SoloConclusionAptitud_nace_desmarcada_y_se_marca_en_un_tipo_de_salud()
    {
        var tipo = CertificadoAptitud();

        tipo.SoloConclusionAptitud.Should().BeFalse();
        tipo.EstablecerSoloConclusionAptitud(true);
        tipo.SoloConclusionAptitud.Should().BeTrue();
        tipo.EstablecerSoloConclusionAptitud(false);
        tipo.SoloConclusionAptitud.Should().BeFalse();
    }

    private static TipoDocumento CertificadoAptitud(string nombre = TipoDocumento.NombreCertificadoAptitud) =>
        new(nombre, 12, aplicaVencimientoAutomatico: true, orden: 1, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.CategoriaEspecialSalud);

    private static void Renombrar(TipoDocumento tipo, string nombre) =>
        tipo.Actualizar(nombre, tipo.VigenciaMeses, tipo.AplicaVencimientoAutomatico, tipo.Orden, tipo.Requerido, tipo.Naturaleza,
            tipo.Notas, "Informe clínico", tipo.CriteriosValidacion, tipo.SeSolicitaA, tipo.Observaciones);

    [Theory]
    [InlineData("Informe clínico")]
    [InlineData("Certificado de aptitud")]
    [InlineData("certificado de aptitud médica")]
    [InlineData("Certificado de aptitud medica")]
    [InlineData("Certificado de aptitud médica (informe)")]
    public void SoloConclusionAptitud_exige_el_nombre_exacto_y_se_pierde_al_renombrar(string otro)
    {
        CertificadoAptitud(otro).Invoking(t => t.EstablecerSoloConclusionAptitud(true)).Should().Throw<InvalidOperationException>();

        var tipo = CertificadoAptitud();
        tipo.EstablecerSoloConclusionAptitud(true);
        Renombrar(tipo, $" {TipoDocumento.NombreCertificadoAptitud} ");
        tipo.SoloConclusionAptitud.Should().BeTrue("el nombre guardado es el mismo");

        Renombrar(tipo, otro);
        tipo.SoloConclusionAptitud.Should().BeFalse();
        tipo.RevelaSalud.Should().BeTrue("vuelve a estar protegido como cualquier otro tipo de salud");

        Renombrar(tipo, TipoDocumento.NombreCertificadoAptitud);
        tipo.SoloConclusionAptitud.Should().BeFalse("entretanto se ha podido archivar en él un informe");
    }

    [Theory]
    [InlineData(SensibilidadDocumental.SinDatosPersonales)]
    [InlineData(SensibilidadDocumental.DatosPersonales)]
    public void SoloConclusionAptitud_solo_se_marca_en_un_tipo_de_categoria_especial_de_salud(SensibilidadDocumental sensibilidad)
    {
        var tipo = new TipoDocumento(TipoDocumento.NombreCertificadoAptitud, 12, aplicaVencimientoAutomatico: true, orden: 1,
            AmbitoAplicacion.Trabajador, sensibilidad: sensibilidad);

        tipo.Invoking(t => t.EstablecerSoloConclusionAptitud(true)).Should().Throw<InvalidOperationException>();
        tipo.SoloConclusionAptitud.Should().BeFalse();
    }

    [Theory]
    [InlineData(AmbitoAplicacion.Cliente)]
    [InlineData(AmbitoAplicacion.Empresa)]
    [InlineData(AmbitoAplicacion.Vehiculo)]
    [InlineData(AmbitoAplicacion.Proyecto)]
    public void SoloConclusionAptitud_solo_se_marca_en_un_tipo_de_ambito_Trabajador(AmbitoAplicacion ambito)
    {
        var tipo = new TipoDocumento(TipoDocumento.NombreCertificadoAptitud, 12, aplicaVencimientoAutomatico: true, orden: 1,
            ambito, sensibilidad: SensibilidadDocumental.CategoriaEspecialSalud);

        tipo.Invoking(t => t.EstablecerSoloConclusionAptitud(true))
            .Should().Throw<InvalidOperationException>().WithMessage("*Trabajador*");
        tipo.SoloConclusionAptitud.Should().BeFalse();
        tipo.Invoking(t => t.EstablecerSoloConclusionAptitud(false)).Should().NotThrow("desmarcar siempre se puede");
    }
}
