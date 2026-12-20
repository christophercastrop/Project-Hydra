using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.ContratosAcceso;

/// <summary>IN-44: un contrato de acceso con varias Empresas contratistas, una participación por cada una.</summary>
public class ParticipacionContratoAccesoTests
{
    private static readonly DateOnly Inicio = new(2026, 3, 1);
    private static readonly DateOnly Fin = new(2026, 3, 31);
    private static readonly Guid Cliente = Guid.NewGuid();
    private static readonly Guid Usuario = Guid.NewGuid();
    private static readonly DateTime Ahora = new(2026, 3, 10, 9, 0, 0, DateTimeKind.Utc);

    private static ContratoAcceso Contrato(Guid contratista, DateOnly? fin = null) =>
        ContratoAcceso.Crear(Cliente, Guid.NewGuid(), contratista, Inicio, fin ?? Fin, null);

    [Theory]
    [InlineData(null, 3)]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(5, 5)]
    public void La_profundidad_cuenta_desde_cada_Empresa_directa_y_respeta_el_limite_del_contrato(int? nivel, int esperado)
    {
        var contrato = Contrato(Guid.NewGuid());
        contrato.FijarCondiciones(new(null, null, nivel, null, null, null));
        contrato.NivelMaxSubcontrata.Should().Be(nivel);
        contrato.Condiciones.NivelMaximoEfectivo.Should().Be(esperado);
        var padre = contrato.Participaciones.Single();
        for (var i = 0; i < esperado; i++)
        {
            var hija = contrato.AnadirParticipacion(Guid.NewGuid(), Inicio, participacionPadreId: padre.Id);
            hija.ParticipacionPadreId.Should().Be(padre.Id);
            padre = hija;
        }
        var version = contrato.Version;
        FluentActions.Invoking(() => contrato.AnadirParticipacion(Guid.NewGuid(), Inicio, participacionPadreId: padre.Id))
            .Should().Throw<InvalidOperationException>();
        contrato.Version.Should().Be(version);
        contrato.AnadirParticipacion(Guid.NewGuid(), Inicio).ParticipacionPadreId.Should().BeNull();
    }

    [Fact]
    public void El_cupo_cuenta_todas_las_ramas_activas_y_no_se_reduce_por_debajo_de_lo_ya_acordado()
    {
        var contrato = Contrato(Guid.NewGuid());
        var raiz = contrato.Participaciones.Single();
        var otra = contrato.AnadirParticipacion(Guid.NewGuid(), Inicio);
        contrato.FijarCondiciones(new(null, null, 2, null, 2, "Dos Empresas"));
        var primera = contrato.AnadirParticipacion(Guid.NewGuid(), Inicio, participacionPadreId: raiz.Id);
        var segunda = contrato.AnadirParticipacion(Guid.NewGuid(), Inicio, participacionPadreId: primera.Id);
        FluentActions.Invoking(() => contrato.AnadirParticipacion(Guid.NewGuid(), Inicio, participacionPadreId: otra.Id))
            .Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => contrato.FijarCondiciones(new(null, null, 1, null, 2, "Dos Empresas")))
            .Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => contrato.FijarCondiciones(new(null, null, 2, null, 1, "Una Empresa")))
            .Should().Throw<InvalidOperationException>();
        contrato.CupoSubcontratas.Should().Be(2);
        contrato.NivelMaxSubcontrata.Should().Be(2);
        FluentActions.Invoking(() => contrato.RetirarParticipacionPorId(primera.Id, Inicio, Usuario, Ahora))
            .Should().Throw<InvalidOperationException>();
        contrato.RetirarParticipacionPorId(segunda.Id, Inicio.AddDays(2), Usuario, Ahora);
        FluentActions.Invoking(() => contrato.RetirarParticipacionPorId(primera.Id, Inicio, Usuario, Ahora))
            .Should().Throw<InvalidOperationException>();
        contrato.RetirarParticipacionPorId(primera.Id, Inicio.AddDays(2), Usuario, Ahora);
        contrato.AnadirParticipacion(Guid.NewGuid(), Inicio.AddDays(3), participacionPadreId: otra.Id);
        FluentActions.Invoking(() => contrato.AnadirParticipacion(Guid.NewGuid(), Inicio.AddDays(3), participacionPadreId: primera.Id))
            .Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void La_retirada_libera_plaza_desde_su_fecha_pero_no_para_un_alta_retroactiva_anterior()
    {
        var contrato = Contrato(Guid.NewGuid());
        var raiz = contrato.Participaciones.Single();
        contrato.FijarCondiciones(new(null, null, null, null, 1, "Una Empresa"));
        var hija = contrato.AnadirParticipacion(Guid.NewGuid(), Inicio.AddDays(3), participacionPadreId: raiz.Id);
        contrato.RetirarParticipacionPorId(hija.Id, Inicio.AddDays(7), Usuario, Ahora);
        foreach (var dia in new[] { Inicio, Inicio.AddDays(6) })
            FluentActions.Invoking(() => contrato.AnadirParticipacion(Guid.NewGuid(), dia, participacionPadreId: raiz.Id))
                .Should().Throw<InvalidOperationException>();
        contrato.AnadirParticipacion(Guid.NewGuid(), Inicio.AddDays(7), participacionPadreId: raiz.Id);
    }

    [Fact]
    public void Cada_alta_exige_una_Participacion_padre_del_mismo_contrato_que_cubra_su_inicio()
    {
        var contrato = Contrato(Guid.NewGuid());
        var ajena = Contrato(Guid.NewGuid()).Participaciones.Single();
        var futura = contrato.AnadirParticipacion(Guid.NewGuid(), Inicio.AddDays(15));
        foreach (var id in new[] { futura.Id, ajena.Id, Guid.Empty })
            FluentActions.Invoking(() => contrato.AnadirParticipacion(Guid.NewGuid(), Inicio, participacionPadreId: id))
                .Should().Throw<InvalidOperationException>();
        var hija = contrato.AnadirParticipacion(Guid.NewGuid(), Inicio.AddDays(16), participacionPadreId: futura.Id);
        FluentActions.Invoking(() => contrato.AnularParticipacionPorId(futura.Id, Usuario, Ahora))
            .Should().Throw<InvalidOperationException>();
        contrato.AnularParticipacionPorId(hija.Id, Usuario, Ahora);
        contrato.AnularParticipacionPorId(futura.Id, Usuario, Ahora);
    }

    [Fact]
    public void El_alta_crea_la_primera_participacion_activa_con_la_Empresa_del_alta_desde_el_inicio()
    {
        var contratista = Guid.NewGuid();

        var contrato = Contrato(contratista);

        var participacion = contrato.Participaciones.Should().ContainSingle().Subject;
        participacion.ContratoAccesoId.Should().Be(contrato.Id);
        participacion.ClienteEmpresarialId.Should().Be(Cliente);
        participacion.EmpresaContratistaId.Should().Be(contratista).And.Be(contrato.EmpresaContratistaId);
        participacion.Estado.Should().Be(EstadoParticipacionContrato.Activa);
        participacion.EstaActiva.Should().BeTrue();
        participacion.FechaAlta.Should().Be(Inicio);
        participacion.FechaRetirada.Should().BeNull();
        participacion.RetiradaPorUsuarioId.Should().BeNull();
        participacion.RetiradaEnUtc.Should().BeNull();
    }

    [Fact]
    public void Anadir_mete_otra_Empresa_contratista_sin_tocar_la_primera_ni_la_columna_de_compatibilidad()
    {
        var primera = Guid.NewGuid();
        var segunda = Guid.NewGuid();
        var contrato = Contrato(primera);

        var nueva = contrato.AnadirParticipacion(segunda, Inicio.AddDays(5));

        contrato.Participaciones.Select(p => p.EmpresaContratistaId).Should().Equal(primera, segunda);
        nueva.ContratoAccesoId.Should().Be(contrato.Id);
        nueva.ClienteEmpresarialId.Should().Be(Cliente);
        nueva.FechaAlta.Should().Be(Inicio.AddDays(5));
        nueva.EstaActiva.Should().BeTrue();
        contrato.EmpresaContratistaId.Should().Be(primera, "la columna de compatibilidad sigue siendo la del alta");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Acortar_el_fin_respeta_el_alta_de_cada_participacion_activa(bool sinFin)
    {
        var contrato = ContratoAcceso.Crear(Cliente, Guid.NewGuid(), Guid.NewGuid(), Inicio, sinFin ? null : Fin, "Original");
        var alta = Inicio.AddDays(19);
        var posterior = contrato.AnadirParticipacion(Guid.NewGuid(), alta);
        var version = contrato.Version;
        var finAnterior = contrato.FechaFin;

        var acortar = () => contrato.Actualizar(Inicio.AddDays(9), CambioNotasContrato.Fijar("Cambio"), Usuario, Ahora.AddDays(15));

        var rechazo = acortar.Should().Throw<ParticipacionPosteriorAlNuevoFinException>().Which;
        rechazo.ParticipacionId.Should().Be(posterior.Id);
        rechazo.FechaAlta.Should().Be(alta);
        rechazo.ParamName.Should().Be("fechaFin");
        contrato.FechaFin.Should().Be(finAnterior);
        contrato.Notas.Should().Be("Original");
        contrato.HistorialVigencia.Should().BeEmpty();
        contrato.Version.Should().Be(version);

        contrato.Actualizar(alta, CambioNotasContrato.Fijar("Cambio"), Usuario, Ahora.AddDays(15));
        contrato.FechaFin.Should().Be(alta);
        contrato.HistorialVigencia.Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Una_participacion_anulada_o_retirada_no_impide_acortar_el_fin(bool anular)
    {
        var contrato = Contrato(Guid.NewGuid());
        var posterior = contrato.AnadirParticipacion(Guid.NewGuid(), Inicio.AddDays(19));
        if (anular)
            contrato.AnularParticipacionPorId(posterior.Id, Usuario, Ahora);
        else
            contrato.RetirarParticipacionPorId(posterior.Id, Inicio.AddDays(21), Usuario, Ahora.AddDays(15));

        contrato.Actualizar(Inicio.AddDays(9), CambioNotasContrato.Conservar, Usuario, Ahora.AddDays(15));

        contrato.FechaFin.Should().Be(Inicio.AddDays(9));
    }

    // ---------------------------------------------------------------- IN-44, parte 2c1: vigencia (D3) y Tenant TEC

    [Fact]
    public void Una_participacion_Activa_cuenta_desde_su_alta_y_no_antes()
    {
        var contrato = Contrato(Guid.NewGuid());
        var futura = contrato.AnadirParticipacion(Guid.NewGuid(), Inicio.AddDays(5));

        futura.VigenteEn(Inicio.AddDays(4)).Should().BeFalse("todavía no ha empezado");
        futura.VigenteEn(Inicio.AddDays(5)).Should().BeTrue("el día del alta ya cuenta");
        futura.VigenteEn(Fin.AddDays(30)).Should().BeTrue("la participación no mira el fin del contrato: eso lo decide el contrato");
    }

    [Fact]
    public void Una_Retirada_cuenta_hasta_la_vispera_de_su_retirada_y_el_dia_de_la_retirada_ya_no()
    {
        var primera = Guid.NewGuid();
        var contrato = Contrato(primera);
        contrato.AnadirParticipacion(Guid.NewGuid(), Inicio);
        contrato.RetirarParticipacion(primera, Inicio.AddDays(5), Usuario, Ahora);
        var retirada = contrato.Participaciones.Single(p => p.EmpresaContratistaId == primera);

        retirada.VigenteEn(Inicio.AddDays(-1)).Should().BeFalse("antes del alta");
        retirada.VigenteEn(Inicio).Should().BeTrue();
        retirada.VigenteEn(Inicio.AddDays(4)).Should().BeTrue("la víspera de la retirada es el último día que cuenta");
        retirada.VigenteEn(Inicio.AddDays(5)).Should().BeFalse("D3: deja de contar el mismo día de la retirada");
        retirada.VigenteEn(Inicio.AddDays(6)).Should().BeFalse();
    }

    [Fact]
    public void Una_Anulada_no_cuenta_ningun_dia()
    {
        var contrato = Contrato(Guid.NewGuid());
        var segunda = Guid.NewGuid();
        var anulada = contrato.AnadirParticipacion(segunda, Inicio.AddDays(15));
        contrato.AnularParticipacion(segunda, Usuario, Ahora);

        anulada.Estado.Should().Be(EstadoParticipacionContrato.Anulada);
        anulada.VigenteEn(Inicio.AddDays(14)).Should().BeFalse();
        anulada.VigenteEn(Inicio.AddDays(15)).Should().BeFalse("ni siquiera el día en que habría empezado");
        anulada.VigenteEn(Inicio.AddDays(20)).Should().BeFalse();
    }

    [Fact]
    public void La_baja_desde_EntidadBase_no_puede_sustituir_la_retirada_ni_borrar_su_historial()
    {
        var contrato = Contrato(Guid.NewGuid());
        var primera = contrato.Participaciones.Single();
        var segunda = contrato.AnadirParticipacion(Guid.NewGuid(), Inicio);
        var version = contrato.Version;
        var dia = Inicio.AddDays(1);

        static void DarDeBaja(EntidadBase entidad) => entidad.MarcarComoEliminado(Usuario);

        FluentActions.Invoking(() => DarDeBaja(segunda))
            .Should().Throw<InvalidOperationException>();
        contrato.Version.Should().Be(version);
        segunda.EstaEliminado.Should().BeFalse();
        segunda.EliminadoEnUtc.Should().BeNull();
        segunda.EliminadoPorUsuarioId.Should().BeNull();
        segunda.VigenteEn(dia).Should().BeTrue();

        contrato.RetirarParticipacionPorId(segunda.Id, dia, Usuario, Ahora);
        contrato.Version.Should().NotBe(version);
        version = contrato.Version;
        FluentActions.Invoking(() => DarDeBaja(primera))
            .Should().Throw<InvalidOperationException>("la baja heredada está prohibida para toda participación, también la última activa");
        FluentActions.Invoking(() => DarDeBaja(segunda))
            .Should().Throw<InvalidOperationException>();
        contrato.Version.Should().Be(version);
        primera.EstaEliminado.Should().BeFalse();
        segunda.VigenteEn(Inicio).Should().BeTrue();
        segunda.VigenteEn(dia).Should().BeFalse();
        segunda.RetiradaPorUsuarioId.Should().Be(Usuario);
    }

    [Fact]
    public void Una_participacion_ya_eliminada_no_cuenta_para_retirar_la_ultima_activa()
    {
        var contrato = Contrato(Guid.NewGuid());
        var primera = contrato.Participaciones.Single();
        var segunda = contrato.AnadirParticipacion(Guid.NewGuid(), Inicio);
        var version = contrato.Version;
        var dia = Inicio.AddDays(1);
        segunda.VigenteEn(dia).Should().BeTrue("control");

        // Simula una fila eliminada por SQL con el rol propietario: la aplicación no puede producirla.
        MarcarEliminadaEnBase(segunda);

        FluentActions.Invoking(() => contrato.RetirarParticipacionPorId(primera.Id, dia, Usuario, Ahora))
            .Should().Throw<InvalidOperationException>().WithMessage("*al menos una Empresa contratista*");
        contrato.Version.Should().Be(version);
        segunda.VigenteEn(dia).Should().BeFalse();
        contrato.Participaciones.Where(p => p.VigenteEn(dia)).Should().Equal(primera);
    }

    [Fact]
    public void Una_participacion_activa_ya_eliminada_no_impide_un_alta_nueva_de_la_misma_Empresa()
    {
        var contrato = Contrato(Guid.NewGuid());
        var otra = Guid.NewGuid();
        var eliminada = contrato.AnadirParticipacion(otra, Inicio);
        FluentActions.Invoking(() => contrato.AnadirParticipacion(otra, Inicio))
            .Should().Throw<InvalidOperationException>("control: la activa no eliminada sí lo impide");

        // Simula una fila eliminada por SQL con el rol propietario, como admite el índice único de la base.
        MarcarEliminadaEnBase(eliminada);

        var nueva = contrato.AnadirParticipacion(otra, Inicio);
        nueva.Should().NotBeSameAs(eliminada);
        contrato.Participaciones.Count(p => p.EmpresaContratistaId == otra && p.EstaActiva).Should().Be(1);
    }

    private static void MarcarEliminadaEnBase(ParticipacionContratoAcceso participacion) =>
        typeof(EntidadBase).GetProperty(nameof(EntidadBase.EstaEliminado))!.SetValue(participacion, true);

    [Fact]
    public void Vincular_el_contrato_refleja_el_Tenant_TEC_solo_en_las_participaciones_de_su_Empresa_contratista()
    {
        var primera = Guid.NewGuid();
        var contrato = Contrato(primera);
        var deOtra = contrato.AnadirParticipacion(Guid.NewGuid(), Inicio);
        var tenantTec = Guid.NewGuid();
        contrato.Participaciones.Should().OnlyContain(p => p.TenantContratistaId == null, "sin vincular, ninguna lo tiene");

        contrato.VincularTenantContratista(tenantTec);

        contrato.Participaciones.Single(p => p.EmpresaContratistaId == primera).TenantContratistaId.Should().Be(tenantTec);
        deOtra.TenantContratistaId.Should().BeNull("la participación de otra Empresa contratista todavía no admite vínculo");
    }

    [Fact]
    public void La_Empresa_contratista_del_contrato_que_vuelve_trae_su_Tenant_TEC_y_otra_Empresa_no()
    {
        var primera = Guid.NewGuid();
        var contrato = Contrato(primera);
        var tenantTec = Guid.NewGuid();
        contrato.VincularTenantContratista(tenantTec);
        contrato.AnadirParticipacion(Guid.NewGuid(), Inicio).TenantContratistaId.Should().BeNull();
        contrato.RetirarParticipacion(primera, Inicio.AddDays(2), Usuario, Ahora);

        var vuelve = contrato.AnadirParticipacion(primera, Inicio.AddDays(3), TratamientoRequisitosReingreso.Conservar, Usuario, Ahora);

        vuelve.TenantContratistaId.Should().Be(tenantTec);
    }

    [Fact]
    public void La_participacion_vigente_de_un_Tenant_TEC_es_la_suya_y_solo_mientras_cuenta()
    {
        var primera = Guid.NewGuid();
        var contrato = Contrato(primera);
        var tenantTec = Guid.NewGuid();
        contrato.VincularTenantContratista(tenantTec);
        contrato.AnadirParticipacion(Guid.NewGuid(), Inicio);

        contrato.ParticipacionVigenteDe(tenantTec, Inicio.AddDays(3))!.EmpresaContratistaId.Should().Be(primera);
        contrato.ParticipacionVigenteDe(Guid.NewGuid(), Inicio.AddDays(3)).Should().BeNull("otro Tenant TEC no tiene participación en este contrato");
        contrato.ParticipacionVigenteDe(tenantTec, Inicio.AddDays(-1)).Should().BeNull("antes del alta");

        contrato.RetirarParticipacion(primera, Inicio.AddDays(5), Usuario, Ahora);

        contrato.ParticipacionVigenteDe(tenantTec, Inicio.AddDays(4)).Should().NotBeNull("la víspera de la retirada todavía cuenta");
        contrato.ParticipacionVigenteDe(tenantTec, Inicio.AddDays(5)).Should()
            .BeNull("retirada: la otra participación del contrato sigue activa, pero no es de este Tenant TEC");
        contrato.TenantContratistaId.Should().Be(tenantTec, "la columna de compatibilidad sigue vinculada y ya no decide");
    }

    [Fact]
    public void Un_contrato_sin_vincular_no_da_participacion_vigente_a_ningun_Tenant()
    {
        var contrato = Contrato(Guid.NewGuid());

        contrato.ParticipacionVigenteDe(Guid.NewGuid(), Inicio.AddDays(3)).Should().BeNull();
    }

    [Fact]
    public void Anadir_rechaza_al_Cliente_empresarial_y_una_Empresa_vacia()
    {
        var contrato = Contrato(Guid.NewGuid());

        FluentActions.Invoking(() => contrato.AnadirParticipacion(Cliente, Inicio))
            .Should().Throw<ArgumentException>().WithMessage("*propio Cliente empresarial*");
        FluentActions.Invoking(() => contrato.AnadirParticipacion(Guid.Empty, Inicio))
            .Should().Throw<ArgumentException>().WithMessage("*debe tener una Empresa contratista*");
        contrato.Participaciones.Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void El_reingreso_exige_una_decision_sin_tocar_la_salida_ni_el_relevo(bool anulada)
    {
        var empresa = Guid.NewGuid();
        var contrato = Contrato(Guid.NewGuid());
        var relevo = contrato.Participaciones.Single();
        FluentActions.Invoking(() => contrato.AnadirParticipacion(empresa, Inicio, TratamientoRequisitosReingreso.Conservar, Usuario, Ahora))
            .Should().Throw<InvalidOperationException>().WithMessage("*no tiene una Participación anterior*");
        var anterior = contrato.AnadirParticipacion(empresa, anulada ? Inicio.AddDays(15) : Inicio);
        if (anulada)
            contrato.AnularParticipacion(empresa, Usuario, Ahora);
        else
            contrato.RetirarParticipacion(empresa, Inicio.AddDays(2), Usuario, Ahora);

        var version = contrato.Version;
        var salida = (anterior.Estado, anterior.FechaRetirada, anterior.RetiradaPorUsuarioId, anterior.RetiradaEnUtc);
        var alta = Inicio.AddDays(4);
        FluentActions.Invoking(() => contrato.AnadirParticipacion(empresa, alta))
            .Should().Throw<InvalidOperationException>().WithMessage("*requisitos*");
        contrato.Version.Should().Be(version);
        contrato.Participaciones.Should().Equal(relevo, anterior);

        var nueva = contrato.AnadirParticipacion(empresa, alta, TratamientoRequisitosReingreso.Conservar, Usuario, Ahora);
        nueva.Id.Should().NotBe(anterior.Id);
        contrato.Version.Should().NotBe(version);
        contrato.Participaciones.Should().Equal(relevo, anterior, nueva);
        (anterior.Estado, anterior.FechaRetirada, anterior.RetiradaPorUsuarioId, anterior.RetiradaEnUtc).Should().Be(salida);
        relevo.EstaActiva.Should().BeTrue();
    }

    [Theory]
    [InlineData(TratamientoRequisitosReingreso.Conservar)]
    [InlineData(TratamientoRequisitosReingreso.Rechazar)]
    [InlineData(TratamientoRequisitosReingreso.Limpiar)]
    public void Solo_la_nueva_Participacion_aplica_la_eleccion_por_fecha_de_subida(TratamientoRequisitosReingreso tratamiento)
    {
        var empresa = Guid.NewGuid();
        var contrato = Contrato(empresa);
        var anterior = contrato.Participaciones.Single();
        var relevo = contrato.AnadirParticipacion(Guid.NewGuid(), Inicio);
        contrato.RetirarParticipacion(empresa, Inicio.AddDays(1), Usuario, Ahora);
        var alta = Inicio.AddDays(2);
        var version = contrato.Version;
        FluentActions.Invoking(() => contrato.AnadirParticipacion(empresa, alta, tratamiento, Guid.Empty, Ahora))
            .Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => contrato.AnadirParticipacion(empresa, alta, tratamiento, Usuario))
            .Should().Throw<InvalidOperationException>();
        contrato.Version.Should().Be(version);

        var nueva = contrato.AnadirParticipacion(empresa, alta, tratamiento, Usuario, Ahora);

        nueva.TratamientoReingreso.Should().Be(tratamiento);
        nueva.ReingresoEnUtc.Should().Be(Ahora);
        nueva.ReingresoPorUsuarioId.Should().Be(Usuario);
        var conserva = tratamiento == TratamientoRequisitosReingreso.Conservar;
        nueva.AdmiteSubida(null).Should().Be(conserva);
        nueva.AdmiteSubida(Ahora.AddDays(-1)).Should().Be(conserva);
        nueva.AdmiteSubida(Ahora).Should().Be(conserva);
        nueva.AdmiteSubida(Ahora.AddSeconds(1)).Should().BeTrue();
        anterior.Estado.Should().Be(EstadoParticipacionContrato.Retirada);
        relevo.EstaActiva.Should().BeTrue();
        foreach (var previa in new[] { anterior, relevo })
        {
            previa.TratamientoReingreso.Should().BeNull();
            previa.ReingresoEnUtc.Should().BeNull();
            previa.ReingresoPorUsuarioId.Should().BeNull();
            previa.AdmiteSubida(null).Should().BeTrue();
        }
    }

    [Theory]
    [InlineData(null, TratamientoRequisitosReingreso.Rechazar)]
    [InlineData(null, TratamientoRequisitosReingreso.Limpiar)]
    [InlineData(TratamientoRequisitosReingreso.Conservar, TratamientoRequisitosReingreso.Rechazar)]
    [InlineData(TratamientoRequisitosReingreso.Rechazar, TratamientoRequisitosReingreso.Limpiar)]
    public void Conservar_hereda_el_ultimo_corte_sin_cambiar_la_eleccion_ni_el_historial(
        TratamientoRequisitosReingreso? primera, TratamientoRequisitosReingreso tratamiento)
    {
        var empresa = Guid.NewGuid();
        var contrato = Contrato(empresa);
        var original = contrato.Participaciones.Single();
        contrato.AnadirParticipacion(Guid.NewGuid(), Inicio);

        ParticipacionContratoAcceso Volver(TratamientoRequisitosReingreso eleccion, DateTime instante)
        {
            var alta = DateOnly.FromDateTime(instante);
            contrato.RetirarParticipacion(empresa, alta.AddDays(-1), Usuario, instante.AddDays(-1));
            return contrato.AnadirParticipacion(empresa, alta, eleccion, Usuario, instante);
        }

        if (primera.HasValue)
            Volver(primera.Value, Ahora.AddDays(-4));
        var corte = Ahora.AddDays(-2);
        var anterior = Volver(tratamiento, corte);
        var nueva = Volver(TratamientoRequisitosReingreso.Conservar, Ahora);

        nueva.TratamientoReingreso.Should().Be(TratamientoRequisitosReingreso.Conservar);
        nueva.ReingresoEnUtc.Should().Be(Ahora);
        nueva.TratamientoCorte.Should().Be(tratamiento);
        nueva.CorteRequisitosEnUtc.Should().Be(corte);
        nueva.AdmiteSubida(null).Should().BeFalse();
        nueva.AdmiteSubida(corte.AddMinutes(-1)).Should().BeFalse();
        nueva.AdmiteSubida(corte).Should().BeFalse();
        nueva.AdmiteSubida(corte.AddSeconds(1)).Should().BeTrue();
        anterior.TratamientoReingreso.Should().Be(tratamiento);
        anterior.ReingresoEnUtc.Should().Be(corte);
        original.AdmiteSubida(null).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Conservar_ignora_la_reincorporacion_anulada_y_solo_hereda_el_corte_efectivo(bool huboRechazoEfectivo)
    {
        var empresa = Guid.NewGuid();
        var contrato = Contrato(empresa);
        contrato.AnadirParticipacion(Guid.NewGuid(), Inicio);
        contrato.RetirarParticipacion(empresa, Inicio.AddDays(1), Usuario, Ahora.AddDays(-8));
        var corte = Ahora.AddDays(-6);
        if (huboRechazoEfectivo)
        {
            contrato.AnadirParticipacion(empresa, DiaDeNegocio.De(corte), TratamientoRequisitosReingreso.Rechazar, Usuario, corte);
            contrato.RetirarParticipacion(empresa, Inicio.AddDays(5), Usuario, Ahora.AddDays(-4));
        }

        var alta = DiaDeNegocio.De(Ahora).AddDays(1);
        var eleccion = huboRechazoEfectivo ? TratamientoRequisitosReingreso.Conservar : TratamientoRequisitosReingreso.Rechazar;
        contrato.AnadirParticipacion(empresa, alta, eleccion, Usuario, Ahora.AddDays(-2));
        contrato.AnularParticipacion(empresa, Usuario, Ahora.AddDays(-1));

        var nueva = contrato.AnadirParticipacion(empresa, alta, TratamientoRequisitosReingreso.Conservar, Usuario, Ahora);

        nueva.CorteRequisitosEnUtc.Should().Be(huboRechazoEfectivo ? corte : null);
        nueva.TratamientoCorte.Should().Be(huboRechazoEfectivo ? TratamientoRequisitosReingreso.Rechazar : null);
        nueva.AdmiteSubida(corte).Should().Be(!huboRechazoEfectivo);
    }

    [Fact]
    public void Conservar_no_hereda_el_rechazo_de_otra_Empresa_contratista_del_mismo_contrato()
    {
        var empresaA = Guid.NewGuid();
        var empresaB = Guid.NewGuid();
        var contrato = Contrato(empresaA);
        contrato.AnadirParticipacion(empresaB, Inicio);
        contrato.RetirarParticipacion(empresaB, Inicio.AddDays(1), Usuario, Ahora.AddDays(-8));
        var corteB = Ahora.AddDays(-6);
        contrato.AnadirParticipacion(empresaB, DiaDeNegocio.De(corteB), TratamientoRequisitosReingreso.Rechazar, Usuario, corteB);
        contrato.RetirarParticipacion(empresaA, Inicio.AddDays(5), Usuario, Ahora.AddDays(-4));

        var nueva = contrato.AnadirParticipacion(empresaA, DiaDeNegocio.De(Ahora), TratamientoRequisitosReingreso.Conservar, Usuario, Ahora);

        nueva.CorteRequisitosEnUtc.Should().BeNull();
        nueva.TratamientoCorte.Should().BeNull();
        nueva.AdmiteSubida(corteB.AddDays(-1)).Should().BeTrue();
    }

    [Fact]
    public void Anadir_rechaza_una_Empresa_que_ya_participa_y_admite_que_vuelva_una_retirada()
    {
        var primera = Guid.NewGuid();
        var segunda = Guid.NewGuid();
        var contrato = Contrato(primera);
        contrato.AnadirParticipacion(segunda, Inicio);

        FluentActions.Invoking(() => contrato.AnadirParticipacion(segunda, Inicio.AddDays(1)))
            .Should().Throw<InvalidOperationException>().WithMessage("*ya participa*");
        FluentActions.Invoking(() => contrato.AnadirParticipacion(primera, Inicio.AddDays(1)))
            .Should().Throw<InvalidOperationException>("la primera participación cuenta igual que las añadidas");

        contrato.RetirarParticipacion(segunda, Inicio.AddDays(2), Usuario, Ahora);
        var vuelta = contrato.AnadirParticipacion(segunda, Inicio.AddDays(3), TratamientoRequisitosReingreso.Conservar, Usuario, Ahora);

        vuelta.EstaActiva.Should().BeTrue();
        contrato.Participaciones.Where(p => p.EmpresaContratistaId == segunda).Select(p => p.Estado)
            .Should().Equal(EstadoParticipacionContrato.Retirada, EstadoParticipacionContrato.Activa);
    }

    [Fact]
    public void Anadir_exige_un_alta_dentro_del_periodo_contratado_y_los_bordes_cuentan()
    {
        var contrato = Contrato(Guid.NewGuid());

        FluentActions.Invoking(() => contrato.AnadirParticipacion(Guid.NewGuid(), Inicio.AddDays(-1)))
            .Should().Throw<ArgumentException>().WithMessage("*antes de su inicio*");
        FluentActions.Invoking(() => contrato.AnadirParticipacion(Guid.NewGuid(), Fin.AddDays(1)))
            .Should().Throw<ArgumentException>().WithMessage("*después de su fin*");

        contrato.AnadirParticipacion(Guid.NewGuid(), Inicio).FechaAlta.Should().Be(Inicio);
        contrato.AnadirParticipacion(Guid.NewGuid(), Fin).FechaAlta.Should().Be(Fin);
    }

    [Fact]
    public void Anadir_en_un_contrato_indefinido_no_tiene_tope_de_fin()
    {
        var contrato = ContratoAcceso.Crear(Cliente, Guid.NewGuid(), Guid.NewGuid(), Inicio, null, null);

        contrato.AnadirParticipacion(Guid.NewGuid(), Inicio.AddYears(3)).EstaActiva.Should().BeTrue();
    }

    [Theory]
    [InlineData(EstadoContratoAcceso.PendienteDeConfirmar, true)]
    [InlineData(EstadoContratoAcceso.Activo, true)]
    [InlineData(EstadoContratoAcceso.Suspendido, true)]
    [InlineData(EstadoContratoAcceso.Finalizado, false)]
    [InlineData(EstadoContratoAcceso.Cancelado, false)]
    [InlineData(EstadoContratoAcceso.Rechazado, false)]
    public void Anadir_y_retirar_solo_en_un_contrato_abierto(EstadoContratoAcceso estado, bool admite)
    {
        var primera = Guid.NewGuid();
        var contrato = EnEstado(estado, primera, out var segunda);

        var anadir = () => contrato.AnadirParticipacion(Guid.NewGuid(), Inicio);
        var retirar = () => contrato.RetirarParticipacion(segunda, Inicio.AddDays(1), Usuario, Ahora);

        if (admite)
        {
            anadir.Should().NotThrow();
            retirar.Should().NotThrow();
        }
        else
        {
            anadir.Should().Throw<InvalidOperationException>().WithMessage($"*{estado}*");
            retirar.Should().Throw<InvalidOperationException>().WithMessage($"*{estado}*");
        }
    }

    [Fact]
    public void Retirar_deja_la_participacion_retirada_con_quien_y_cuando()
    {
        var primera = Guid.NewGuid();
        var segunda = Guid.NewGuid();
        var contrato = Contrato(primera);
        contrato.AnadirParticipacion(segunda, Inicio.AddDays(2));

        contrato.RetirarParticipacion(segunda, Inicio.AddDays(2), Usuario, Ahora);

        var retirada = contrato.Participaciones.Single(p => p.EmpresaContratistaId == segunda);
        retirada.Estado.Should().Be(EstadoParticipacionContrato.Retirada);
        retirada.EstaActiva.Should().BeFalse();
        retirada.FechaRetirada.Should().Be(Inicio.AddDays(2), "el día de alta vale como retirada");
        retirada.RetiradaPorUsuarioId.Should().Be(Usuario);
        retirada.RetiradaEnUtc.Should().Be(Ahora);
        contrato.Participaciones.Single(p => p.EmpresaContratistaId == primera).EstaActiva.Should().BeTrue();
    }

    [Fact]
    public void Retirar_la_ultima_participacion_activa_falla_y_no_la_toca()
    {
        var primera = Guid.NewGuid();
        var segunda = Guid.NewGuid();
        var contrato = Contrato(primera);

        FluentActions.Invoking(() => contrato.RetirarParticipacion(primera, Inicio, Usuario, Ahora))
            .Should().Throw<InvalidOperationException>().WithMessage("*al menos una Empresa contratista*");
        contrato.Participaciones.Single().EstaActiva.Should().BeTrue();

        // Con una segunda, se retira la primera; y entonces la segunda pasa a ser la última.
        contrato.AnadirParticipacion(segunda, Inicio);
        contrato.RetirarParticipacion(primera, Inicio, Usuario, Ahora);
        FluentActions.Invoking(() => contrato.RetirarParticipacion(segunda, Inicio, Usuario, Ahora))
            .Should().Throw<InvalidOperationException>().WithMessage("*al menos una Empresa contratista*");
    }

    [Fact]
    public void Retirar_rechaza_una_Empresa_que_no_participa_una_ya_retirada_y_datos_invalidos()
    {
        var primera = Guid.NewGuid();
        var segunda = Guid.NewGuid();
        var tercera = Guid.NewGuid();
        var contrato = Contrato(primera);
        contrato.AnadirParticipacion(segunda, Inicio.AddDays(5));
        contrato.AnadirParticipacion(tercera, Inicio);

        FluentActions.Invoking(() => contrato.RetirarParticipacion(Guid.NewGuid(), Inicio.AddDays(6), Usuario, Ahora))
            .Should().Throw<InvalidOperationException>().WithMessage("*no participa*");
        FluentActions.Invoking(() => contrato.RetirarParticipacion(segunda, Inicio.AddDays(4), Usuario, Ahora))
            .Should().Throw<ArgumentException>().WithMessage("*anterior a la de alta*");
        FluentActions.Invoking(() => contrato.RetirarParticipacion(segunda, Inicio.AddDays(6), Guid.Empty, Ahora))
            .Should().Throw<ArgumentException>().WithMessage("*quién*");
        contrato.Participaciones.Single(p => p.EmpresaContratistaId == segunda).EstaActiva.Should().BeTrue();

        contrato.RetirarParticipacion(segunda, Inicio.AddDays(6), Usuario, Ahora);
        FluentActions.Invoking(() => contrato.RetirarParticipacion(segunda, Inicio.AddDays(7), Usuario, Ahora))
            .Should().Throw<InvalidOperationException>().WithMessage("*no participa*", "una retirada ya no es activa");
    }

    [Fact]
    public void Volver_exige_un_alta_desde_el_dia_siguiente_a_la_ultima_retirada_de_esa_Empresa()
    {
        var segunda = Guid.NewGuid();
        var contrato = Contrato(Guid.NewGuid());
        contrato.AnadirParticipacion(segunda, Inicio);
        contrato.RetirarParticipacion(segunda, Inicio.AddDays(4), Usuario, Ahora);

        FluentActions.Invoking(() => contrato.AnadirParticipacion(segunda, Inicio.AddDays(3)))
            .Should().Throw<ArgumentException>().WithMessage("*día siguiente a su última retirada*", "la víspera de la retirada la participación anterior aún cuenta");
        FluentActions.Invoking(() => contrato.AnadirParticipacion(segunda, Inicio.AddDays(1)))
            .Should().Throw<ArgumentException>("tampoco dentro del periodo que ya cubrió");

        var diaRetirada = Inicio.AddDays(4);
        FluentActions.Invoking(() => contrato.AnadirParticipacion(segunda, diaRetirada))
            .Should().Throw<ArgumentException>().WithMessage("*día siguiente a su última retirada*");
        contrato.Participaciones.Should().NotContain(p => p.EmpresaContratistaId == segunda && p.VigenteEn(diaRetirada));

        var reingreso = contrato.AnadirParticipacion(segunda, diaRetirada.AddDays(1), TratamientoRequisitosReingreso.Conservar, Usuario, Ahora);
        reingreso.EstaActiva.Should().BeTrue();
        contrato.Participaciones.Count(p => p.EmpresaContratistaId == segunda && p.VigenteEn(diaRetirada.AddDays(1)))
            .Should().Be(1);
    }

    [Fact]
    public void Retirar_no_se_programa_ni_pasa_del_fin_contratado()
    {
        var hoy = DiaDeNegocio.De(Ahora);
        var segunda = Guid.NewGuid();
        var futura = Guid.NewGuid();
        var contrato = Contrato(Guid.NewGuid());
        contrato.AnadirParticipacion(segunda, Inicio);
        contrato.AnadirParticipacion(futura, hoy.AddDays(5));

        FluentActions.Invoking(() => contrato.RetirarParticipacion(segunda, hoy.AddDays(1), Usuario, Ahora))
            .Should().Throw<ArgumentException>().WithMessage("*posterior a hoy*");
        var trasElFin = new DateTime(2026, 4, 10, 9, 0, 0, DateTimeKind.Utc);
        FluentActions.Invoking(() => contrato.RetirarParticipacion(segunda, Fin.AddDays(1), Usuario, trasElFin))
            .Should().Throw<ArgumentException>().WithMessage("*fin contratado*", "un contrato vencido sin finalizar sigue abierto");
        FluentActions.Invoking(() => contrato.RetirarParticipacion(futura, hoy, Usuario, Ahora))
            .Should().Throw<InvalidOperationException>().WithMessage("*se anula, no se retira*");

        contrato.RetirarParticipacion(segunda, hoy, Usuario, Ahora);
        contrato.Participaciones.Count(p => p.EstaActiva).Should().Be(2);
    }

    [Fact]
    public void Anular_la_que_aun_no_ha_empezado_no_cuenta_dias_y_no_bloquea_la_vuelta()
    {
        var hoy = DiaDeNegocio.De(Ahora);
        var futura = Guid.NewGuid();
        var contrato = Contrato(Guid.NewGuid());
        contrato.AnadirParticipacion(futura, hoy.AddDays(5));

        contrato.AnularParticipacion(futura, Usuario, Ahora);

        var anulada = contrato.Participaciones.Single(p => p.EmpresaContratistaId == futura);
        anulada.Estado.Should().Be(EstadoParticipacionContrato.Anulada);
        anulada.EstaActiva.Should().BeFalse();
        anulada.FechaRetirada.Should().BeNull("no llegó a estar ningún día en el contrato");
        anulada.RetiradaPorUsuarioId.Should().Be(Usuario);
        anulada.RetiradaEnUtc.Should().Be(Ahora);

        // Vuelve con una participación nueva, también antes de la fecha de alta anulada.
        contrato.AnadirParticipacion(futura, hoy.AddDays(1), TratamientoRequisitosReingreso.Conservar, Usuario, Ahora).EstaActiva.Should().BeTrue();
        contrato.Participaciones.Where(p => p.EmpresaContratistaId == futura).Select(p => p.Estado)
            .Should().Equal(EstadoParticipacionContrato.Anulada, EstadoParticipacionContrato.Activa);
    }

    [Fact]
    public void Anular_exige_que_no_haya_empezado_que_no_sea_la_ultima_activa_y_un_contrato_abierto()
    {
        var hoy = DiaDeNegocio.De(Ahora);
        var primera = Guid.NewGuid();
        var deHoy = Guid.NewGuid();
        var futura = Guid.NewGuid();
        var contrato = Contrato(primera);
        contrato.AnadirParticipacion(deHoy, hoy);

        FluentActions.Invoking(() => contrato.AnularParticipacion(deHoy, Usuario, Ahora))
            .Should().Throw<InvalidOperationException>().WithMessage("*se retira, no se anula*", "el día de alta ya cuenta");
        FluentActions.Invoking(() => contrato.AnularParticipacion(Guid.NewGuid(), Usuario, Ahora))
            .Should().Throw<InvalidOperationException>().WithMessage("*no participa*");

        // La última activa no se anula aunque sea futura: un contrato que aún no ha empezado y tiene una sola participación.
        // Con D3 no se llega ahí retirando la anterior: la retirada exige que otra esté vigente el propio día de la retirada.
        var soloFutura = ContratoAcceso.Crear(Cliente, Guid.NewGuid(), futura, hoy.AddDays(1), Fin, null);
        FluentActions.Invoking(() => soloFutura.AnularParticipacion(futura, Usuario, Ahora))
            .Should().Throw<InvalidOperationException>().WithMessage("*al menos una Empresa contratista*");

        var cerrado = Contrato(Guid.NewGuid());
        var otra = Guid.NewGuid();
        cerrado.AnadirParticipacion(otra, hoy.AddDays(3));
        cerrado.Finalizar(hoy);
        FluentActions.Invoking(() => cerrado.AnularParticipacion(otra, Usuario, Ahora))
            .Should().Throw<InvalidOperationException>().WithMessage($"*{EstadoContratoAcceso.Finalizado}*");
    }

    [Fact]
    public void Anadir_y_retirar_renuevan_la_Version_del_contrato()
    {
        var segunda = Guid.NewGuid();
        var contrato = Contrato(Guid.NewGuid());
        var inicial = contrato.Version;

        contrato.AnadirParticipacion(segunda, Inicio);
        var trasAnadir = contrato.Version;
        contrato.RetirarParticipacion(segunda, Inicio, Usuario, Ahora);

        trasAnadir.Should().NotBe(inicial, "el cambio vive en otra tabla: sin renovar, EF no comprobaría la concurrencia del contrato");
        contrato.Version.Should().NotBe(trasAnadir);
    }

    [Fact]
    public void Anular_renueva_la_Version_del_contrato()
    {
        var futura = Guid.NewGuid();
        var contrato = Contrato(Guid.NewGuid());
        contrato.AnadirParticipacion(futura, DiaDeNegocio.De(Ahora).AddDays(3));
        var trasAnadir = contrato.Version;

        contrato.AnularParticipacion(futura, Usuario, Ahora);

        contrato.Version.Should().NotBe(trasAnadir, "la anulación también cambia las Empresas contratistas del contrato");
    }

    [Fact]
    public void Una_Anulada_no_cuenta_como_otra_activa_ni_al_anular_ni_al_retirar()
    {
        var hoy = DiaDeNegocio.De(Ahora);
        var primera = Guid.NewGuid();
        var deManana = Guid.NewGuid();
        var anulada = Guid.NewGuid();

        // Anular: un contrato que empieza mañana con tres participaciones, la del alta y otra anuladas. La de mañana es la
        // última activa. (La retirada no deja una futura sola: otra tiene que estar vigente el propio día de la retirada.)
        var contrato = ContratoAcceso.Crear(Cliente, Guid.NewGuid(), primera, hoy.AddDays(1), Fin, null);
        contrato.AnadirParticipacion(deManana, hoy.AddDays(1));
        contrato.AnadirParticipacion(anulada, hoy.AddDays(3));
        contrato.AnularParticipacion(anulada, Usuario, Ahora);
        contrato.AnularParticipacion(primera, Usuario, Ahora);
        contrato.Participaciones.Select(p => p.Estado).Should().Equal(
            EstadoParticipacionContrato.Anulada, EstadoParticipacionContrato.Activa, EstadoParticipacionContrato.Anulada);
        FluentActions.Invoking(() => contrato.AnularParticipacion(deManana, Usuario, Ahora))
            .Should().Throw<InvalidOperationException>().WithMessage("*al menos una Empresa contratista*");
        contrato.Participaciones.Single(p => p.EmpresaContratistaId == deManana).EstaActiva.Should().BeTrue();

        // Retirar: la del alta y una anulada que habría entrado mañana. La del alta es la última activa.
        var otro = Contrato(primera);
        otro.AnadirParticipacion(anulada, hoy.AddDays(1));
        otro.AnularParticipacion(anulada, Usuario, Ahora);
        FluentActions.Invoking(() => otro.RetirarParticipacion(primera, hoy, Usuario, Ahora))
            .Should().Throw<InvalidOperationException>().WithMessage("*al menos una Empresa contratista*");
        otro.Participaciones.Single(p => p.EmpresaContratistaId == primera).EstaActiva.Should().BeTrue();
    }

    /// <summary>
    /// El hallazgo ALTA de Gemini sobre la parte 1 de IN-44: con la Empresa contratista actual y una futura, retirar la
    /// actual dejaba el contrato sin nadie hasta el alta de la futura, y la futura quedaba atrapada (última activa, no se
    /// anula; sin empezar, no se retira). Ahora la retirada se rechaza y la futura se sigue pudiendo anular.
    /// </summary>
    [Fact]
    public void Retirar_la_actual_con_solo_una_futura_que_entra_mas_tarde_falla_y_la_futura_no_queda_atrapada()
    {
        var hoy = DiaDeNegocio.De(Ahora);
        var actual = Guid.NewGuid();
        var futura = Guid.NewGuid();
        var contrato = Contrato(actual);
        contrato.AnadirParticipacion(futura, hoy.AddDays(3));

        FluentActions.Invoking(() => contrato.RetirarParticipacion(actual, hoy, Usuario, Ahora))
            .Should().Throw<InvalidOperationException>().WithMessage("*sin Empresa contratista algún día*");
        contrato.Participaciones.Should().OnlyContain(p => p.EstaActiva, "la retirada rechazada no toca nada");

        contrato.AnularParticipacion(futura, Usuario, Ahora);
        contrato.Participaciones.Single(p => p.EmpresaContratistaId == futura).Estado.Should().Be(EstadoParticipacionContrato.Anulada);
    }

    /// <summary>
    /// La guarda de continuidad solo cuenta participaciones Activa: una Anulada o una Retirada con el alta a tiempo no
    /// cubren el día de la retirada, aunque haya otra activa (tardía) y la guarda común de la última activa no la pare antes.
    /// </summary>
    [Fact]
    public void La_continuidad_no_la_cubre_una_Anulada_ni_una_Retirada_con_el_alta_a_tiempo()
    {
        var hoy = DiaDeNegocio.De(Ahora);
        var actual = Guid.NewGuid();
        var tardia = Guid.NewGuid();
        var otra = Guid.NewGuid();

        var conAnulada = Contrato(actual);
        conAnulada.AnadirParticipacion(tardia, hoy.AddDays(5));
        conAnulada.AnadirParticipacion(otra, hoy.AddDays(1));
        conAnulada.AnularParticipacion(otra, Usuario, Ahora);
        FluentActions.Invoking(() => conAnulada.RetirarParticipacion(actual, hoy, Usuario, Ahora))
            .Should().Throw<InvalidOperationException>().WithMessage("*sin Empresa contratista algún día*");
        conAnulada.Participaciones.Single(p => p.EmpresaContratistaId == actual).EstaActiva.Should().BeTrue();

        var conRetirada = Contrato(actual);
        conRetirada.AnadirParticipacion(otra, Inicio);
        conRetirada.RetirarParticipacion(otra, Inicio.AddDays(2), Usuario, Ahora);
        conRetirada.AnadirParticipacion(tardia, hoy.AddDays(5));
        FluentActions.Invoking(() => conRetirada.RetirarParticipacion(actual, hoy, Usuario, Ahora))
            .Should().Throw<InvalidOperationException>().WithMessage("*sin Empresa contratista algún día*");
        conRetirada.Participaciones.Single(p => p.EmpresaContratistaId == actual).EstaActiva.Should().BeTrue();
    }

    /// <summary>Un argumento inválido de la retirada se rechaza como tal aunque la continuidad también fallara.</summary>
    [Fact]
    public void Los_errores_de_argumento_de_la_retirada_van_antes_que_la_continuidad()
    {
        var primera = Guid.NewGuid();
        var segunda = Guid.NewGuid();
        var tercera = Guid.NewGuid();
        var contrato = Contrato(primera);
        contrato.AnadirParticipacion(segunda, Inicio.AddDays(2));
        contrato.AnadirParticipacion(tercera, Inicio.AddDays(6));
        contrato.RetirarParticipacion(primera, Inicio.AddDays(5), Usuario, Ahora);

        // Retirar la segunda en Inicio+1 o Inicio+3 dejaría días sin nadie hasta Inicio+6, pero el defecto es otro.
        FluentActions.Invoking(() => contrato.RetirarParticipacion(segunda, Inicio.AddDays(1), Usuario, Ahora))
            .Should().Throw<ArgumentException>().WithMessage("*anterior a la de alta*");
        FluentActions.Invoking(() => contrato.RetirarParticipacion(segunda, Inicio.AddDays(3), Guid.Empty, Ahora))
            .Should().Throw<ArgumentException>().WithMessage("*quién*");
        FluentActions.Invoking(() => contrato.RetirarParticipacion(segunda, Inicio.AddDays(3), Usuario, Ahora))
            .Should().Throw<InvalidOperationException>().WithMessage("*sin Empresa contratista algún día*");
    }

    [Theory]
    [InlineData(0, true)]   // relevo el mismo día de la retirada: la otra cuenta ese día, ningún día sin Empresa contratista
    [InlineData(1, false)]  // entra al día siguiente: el día de la retirada ya no cuenta la actual (D3) y quedaría sin nadie
    [InlineData(2, false)]  // entra dos días después: dos días sin nadie
    public void Retirar_exige_que_otra_este_en_el_contrato_el_propio_dia_de_la_retirada(int diasHastaLaOtra, bool admite)
    {
        var hoy = DiaDeNegocio.De(Ahora);
        var actual = Guid.NewGuid();
        var otra = Guid.NewGuid();

        // Con hoy como retirada y la otra todavía futura (o de hoy).
        var contrato = Contrato(actual);
        contrato.AnadirParticipacion(otra, hoy.AddDays(diasHastaLaOtra));
        var retirarHoy = () => contrato.RetirarParticipacion(actual, hoy, Usuario, Ahora);

        // Con una retirada pasada y la otra ya empezada: cuenta el día de la fecha de retirada, no hoy.
        var empezado = Contrato(actual);
        empezado.AnadirParticipacion(otra, Inicio.AddDays(5));
        var retirarAntes = () => empezado.RetirarParticipacion(actual, Inicio.AddDays(5 - diasHastaLaOtra), Usuario, Ahora);

        if (admite)
        {
            retirarHoy();
            retirarAntes();
            contrato.Participaciones.Single(p => p.EmpresaContratistaId == actual).Estado.Should().Be(EstadoParticipacionContrato.Retirada);
            empezado.Participaciones.Single(p => p.EmpresaContratistaId == actual).FechaRetirada.Should().Be(Inicio.AddDays(5));
            // El relevo cubre el día de la retirada sin hueco: la saliente ya no cuenta y la entrante sí.
            var diaDelRelevo = empezado.Participaciones.Single(p => p.EmpresaContratistaId == actual).FechaRetirada!.Value;
            empezado.Participaciones.Where(p => p.VigenteEn(diaDelRelevo)).Select(p => p.EmpresaContratistaId).Should().Equal(otra);
        }
        else
        {
            retirarHoy.Should().Throw<InvalidOperationException>().WithMessage("*sin Empresa contratista algún día*");
            retirarAntes.Should().Throw<InvalidOperationException>().WithMessage("*sin Empresa contratista algún día*");
            contrato.Participaciones.Should().OnlyContain(p => p.EstaActiva);
            empezado.Participaciones.Should().OnlyContain(p => p.EstaActiva);
        }
    }

    /// <summary>
    /// Un contrato con dos participaciones activas (la del alta y <paramref name="segunda"/>) en el estado pedido. La
    /// segunda se añade antes de la transición, cuando el contrato aún está abierto.
    /// </summary>
    private static ContratoAcceso EnEstado(EstadoContratoAcceso estado, Guid primera, out Guid segunda)
    {
        var pendiente = estado is EstadoContratoAcceso.PendienteDeConfirmar or EstadoContratoAcceso.Rechazado;
        var contrato = ContratoAcceso.Crear(Cliente, Guid.NewGuid(), primera, Inicio, Fin, null, pendienteDeConfirmar: pendiente);
        segunda = Guid.NewGuid();
        contrato.AnadirParticipacion(segunda, Inicio);
        switch (estado)
        {
            case EstadoContratoAcceso.Rechazado: contrato.RechazarPorTenantContratista(); break;
            case EstadoContratoAcceso.Suspendido: contrato.Suspender(); break;
            case EstadoContratoAcceso.Finalizado: contrato.Finalizar(Inicio.AddDays(5)); break;
            case EstadoContratoAcceso.Cancelado: contrato.Cancelar(Inicio.AddDays(-1), tieneActividad: false); break;
        }
        contrato.Estado.Should().Be(estado);
        return contrato;
    }
}
