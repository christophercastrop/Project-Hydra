using System.Text.Json;
using CaeManager.Application.Centros;
using CaeManager.Application.Dashboard;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Dashboard;
using FluentAssertions;

namespace CaeManager.Application.Tests.Dashboard;

public class AltasDeCentroTests
{
    private static readonly MesCuadroDireccion Enero = new(2027, 1);
    private static readonly DateTime Alta = new(2026, 12, 31, 23, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Baja = new(2027, 1, 31, 22, 59, 59, DateTimeKind.Utc);
    private static readonly Guid ClienteEmpresarial = Guid.NewGuid();
    private static readonly Guid Centro = Guid.NewGuid();

    private static CentroMedido Sede(DateTime alta, DateTime? baja) =>
        new(Centro, ClienteEmpresarial, "Norte", new VidaDeRegistro
        {
            CreadoEnUtc = alta,
            EstaEliminado = baja.HasValue,
            EliminadoEnUtc = baja,
        }, ViaAltaCentro.Outbound);

    private static ActoCentro Registro(string tipo, object datos, Guid? id = null, bool nuevo = true, DateTime? fecha = null) =>
        ActividadDeCentros.Extraer(new ActoAuditado(tipo, id ?? Guid.NewGuid(), fecha ?? Alta.AddDays(1), nuevo, JsonSerializer.Serialize(datos)));

    private static ActividadDeCentros Historia(params ActoCentro[] actos) => new(
    [
        Registro("Centro", new { EliminadoEnUtc = (DateTime?)null }, Centro, fecha: Alta),
        .. actos,
        Registro("Centro", new { EliminadoEnUtc = Baja }, Centro, false, Baja),
    ]);

    private static AltaCentroDelMes Resultado(ActividadDeCentros actividad, DateTime? corte = null) =>
        AltasDeCentro.Resolver(new MesAMedir(Enero, corte ?? Enero.FinUtc), [Sede(Alta, Baja)], actividad)!.Single();

    [Theory]
    [InlineData(ViaAltaCentro.PropioInbound, 0)]
    [InlineData(ViaAltaCentro.Outbound, 1)]
    [InlineData(null, 1)]
    public void La_via_original_decide_tanto_con_actividad_como_al_restaurar_tras_una_exencion(
        ViaAltaCentro? via, int esperadas)
    {
        var sede = Sede(Alta, Baja) with { ViaAlta = via };
        var enero = new MesAMedir(Enero, Enero.FinUtc);
        var conVisita = Historia(new ActoCentro("Directo", Guid.NewGuid(), Alta.AddHours(1), Centro));
        AltasDeCentro.Resolver(enero, [sede], conVisita)!.Count(a => a.Cobrable).Should().Be(esperadas);

        var febrero = new MesCuadroDireccion(2027, 2);
        var restaurada = Sede(Alta, null) with { ViaAlta = via };
        var historia = Historia(new ActoCentro("Restauracion", Centro, febrero.InicioUtc));
        AltasDeCentro.Resolver(new MesAMedir(febrero, febrero.FinUtc), [restaurada], historia)!
            .Count(a => a.Cobrable).Should().Be(esperadas);
    }

    [Fact]
    public void Enero_empieza_a_las_23_utc_y_la_baja_al_entrar_febrero_cuenta()
    {
        var diciembre = new MesCuadroDireccion(2026, 12);
        AltasDeCentro.Resolver(new MesAMedir(diciembre, Alta), [Sede(Alta.AddDays(-1), Alta.AddTicks(-1))], Historia())
            .Should().BeNull();
        var febrero = Baja.AddSeconds(1);
        var altas = AltasDeCentro.Resolver(new MesAMedir(Enero, febrero),
            [Sede(Alta.AddTicks(-1), Baja), Sede(Alta, febrero), Sede(febrero, null)], new ActividadDeCentros([]));
        altas!.Should().ContainSingle().Which.Motivo.Should().Be(MotivoAltaCentro.Ordinaria);
        Resultado(Historia()).Cobrable.Should().BeFalse();
        Resultado(Historia(), Baja.AddTicks(-1)).Cobrable.Should().BeTrue();
        Resultado(Historia(), Baja).Cobrable.Should().BeFalse();
    }

    [Fact]
    public void El_ultimo_instante_de_marzo_y_el_primero_de_abril_estan_en_horario_de_verano()
    {
        var abril = new DateTime(2027, 3, 31, 22, 0, 0, DateTimeKind.Utc);
        var marzo = new MesCuadroDireccion(2027, 3);
        var altas = AltasDeCentro.Resolver(new MesAMedir(marzo, abril),
            [Sede(abril.AddTicks(-1), abril), Sede(abril, null)], new ActividadDeCentros([]));
        altas!.Should().ContainSingle().Which.AltaUtc.Should().Be(abril.AddTicks(-1));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void La_Visita_en_el_instante_del_alta_o_de_la_baja_cuenta_como_actividad(bool enElAlta)
    {
        var visita = Registro("Visita", new { CentroId = Centro }, fecha: enElAlta ? Alta : Baja);

        var alta = Resultado(Historia(visita));

        alta.Motivo.Should().Be(MotivoAltaCentro.ConActividad);
        alta.Cobrable.Should().BeTrue();
    }

    [Fact]
    public void La_restauracion_tras_un_alta_exenta_entra_exactamente_al_llegar_al_corte()
    {
        var febrero = new MesCuadroDireccion(2027, 2);
        var restauracion = febrero.InicioUtc.AddDays(2);
        var historia = Historia(new ActoCentro("Restauracion", Centro, restauracion));
        var sede = Sede(Alta, null);

        AltasDeCentro.Resolver(new MesAMedir(febrero, restauracion.AddTicks(-1)), [sede], historia)!
            .Should().BeEmpty();
        var alta = AltasDeCentro.Resolver(new MesAMedir(febrero, restauracion), [sede], historia)!
            .Should().ContainSingle().Which;
        alta.AltaUtc.Should().Be(restauracion);
        alta.Motivo.Should().Be(MotivoAltaCentro.Ordinaria);
        alta.Cobrable.Should().BeTrue();
    }

    [Theory]
    [InlineData("Asignacion")]
    [InlineData("Visita")]
    [InlineData("Gestion")]
    [InlineData("Incidencia")]
    [InlineData("VerificacionExternaSubcontrata")]
    [InlineData("DocumentoGenerado")]
    [InlineData("SolicitudPrioridadDocumento")]
    [InlineData("RegistroAcceso")]
    [InlineData("SolicitudPermisoTrabajoCentro")]
    [InlineData("TrabajoProgramadoCentro")]
    [InlineData("SucesoPreventivoCentro")]
    [InlineData("DocumentoInformacionCentro")]
    public void Cuenta_el_acto_aunque_se_borrara_o_anulara(string tipo)
    {
        var id = Guid.NewGuid();
        var registro = Registro(tipo, new { CentroId = Centro, FechaInicio = Baja.AddYears(1) }, id);
        var anulacion = Registro(tipo, new { EstaEliminado = true, EstaCancelada = true }, id, false, Alta.AddDays(2));
        Resultado(Historia(registro, anulacion)).Motivo.Should().Be(MotivoAltaCentro.ConActividad);
    }

    [Fact]
    public void La_preparacion_un_documento_general_y_la_acreditacion_pendiente_no_son_actividad()
    {
        var canal = Guid.NewGuid();
        var historial = Historia(
            Registro("Proyecto", new { CentroId = Centro }),
            Registro("Documento", new { ProyectoId = (Guid?)null, CentroDestinatarioId = Centro }),
            Registro("CanalGestionDocumental", new { CentroId = Centro }, canal),
            Registro("AcreditacionDocumentoPlataforma", new { CanalGestionDocumentalId = canal, Estado = 0 }),
            Registro("Visita", new { CentroId = Guid.NewGuid() }),
            Registro("Visita", new { CentroId = Centro }, fecha: Baja.AddTicks(1)),
            Registro("Visita", new { CentroId = Centro }, fecha: Alta.AddTicks(-1)),
            Registro("ReclamacionDocumental", new { ClienteId = Guid.NewGuid() }));
        Resultado(historial).Motivo.Should().Be(MotivoAltaCentro.SinActividad);
    }

    [Theory]
    [InlineData("ProyectoTecnico")]
    [InlineData("Documento")]
    public void El_trabajo_del_evento_cuenta_por_el_Centro_del_Proyecto(string tipo)
    {
        var proyecto = Guid.NewGuid();
        Resultado(Historia(Registro("Proyecto", new { CentroId = Centro, Tipo = "Evento" }, proyecto),
            Registro(tipo, new { ProyectoId = proyecto }))).Motivo.Should().Be(MotivoAltaCentro.ConActividad);
    }

    [Fact]
    public void Una_subida_deshecha_conserva_el_canal_de_la_acreditacion()
    {
        var canal = Guid.NewGuid();
        var id = Guid.NewGuid();
        Resultado(Historia(Registro("CanalGestionDocumental", new { CentroId = Centro }, canal),
            Registro("AcreditacionDocumentoPlataforma", new { CanalGestionDocumentalId = canal, Estado = 0 }, id),
            Registro("AcreditacionDocumentoPlataforma", new { Estado = 1 }, id, false),
            Registro("AcreditacionDocumentoPlataforma", new { Estado = 0 }, id, false)))
            .Motivo.Should().Be(MotivoAltaCentro.ConActividad);
    }

    [Fact]
    public void Una_restauracion_posterior_no_borra_la_baja_al_corte_y_una_anterior_si()
    {
        var antes = Baja.AddHours(-2);
        var restaurado = Sede(Alta, null);
        var historia = new ActividadDeCentros([
            Registro("Centro", new { CreadoEnUtc = Alta }, Centro, fecha: Alta),
            Registro("Centro", new { EliminadoEnUtc = antes.AddTicks(7) }, Centro, false, antes.AddSeconds(1)),
            Registro("Centro", new { EstaEliminado = false }, Centro, false, Baja),
        ]);
        historia.Motivo(restaurado, antes.AddMinutes(1), Enero.FinUtc).Should().Be(MotivoAltaCentro.SinActividad);
        historia.Motivo(Sede(Alta, antes), antes.AddMinutes(1), Enero.FinUtc).Should().Be(MotivoAltaCentro.SinActividad);
        historia.Motivo(restaurado, Baja, Enero.FinUtc).Should().Be(MotivoAltaCentro.Ordinaria);
    }

    [Fact]
    public void La_actividad_y_la_duda_global_respetan_la_baja_efectiva_y_la_restauracion()
    {
        var baja = Alta.AddDays(1);
        var vuelta = Alta.AddDays(3);
        MotivoAltaCentro Motivo(ActoCentro acto) => Resultado(Historia(
            new ActoCentro("Baja", Centro, baja.AddHours(2), Baja: baja),
            new ActoCentro("Restauracion", Centro, vuelta),
            acto)).Motivo;

        var visita = new ActoCentro("Directo", Guid.NewGuid(), baja, Centro);
        Motivo(visita).Should().Be(MotivoAltaCentro.ConActividad);
        Motivo(visita with { FechaUtc = baja.AddMinutes(1) }).Should().Be(MotivoAltaCentro.SinActividad);
        Motivo(visita with { FechaUtc = vuelta }).Should().Be(MotivoAltaCentro.ConActividad);
        var duda = new ActoCentro("Incompleto", Guid.NewGuid(), vuelta.AddMinutes(-1));
        Motivo(duda).Should().Be(MotivoAltaCentro.SinActividad);
        Motivo(duda with { FechaUtc = vuelta }).Should().Be(MotivoAltaCentro.ActividadDesconocida);
    }

    [Fact]
    public void Si_falta_una_baja_o_una_restauracion_intermedia_se_cobra_por_duda()
    {
        var baja = new ActoCentro("Baja", Centro, Alta.AddDays(1), Baja: Alta.AddDays(1));
        var vuelta = new ActoCentro("Restauracion", Centro, Alta.AddDays(2));
        Resultado(Historia(baja)).Motivo.Should().Be(MotivoAltaCentro.ActividadDesconocida);
        Resultado(Historia(vuelta)).Motivo.Should().Be(MotivoAltaCentro.ActividadDesconocida);
    }

    [Fact]
    public void Restaurar_en_el_mes_de_creacion_conserva_la_fecha_original_y_no_devenga_otra_alta()
    {
        var historia = Historia(
            new ActoCentro("Baja", Centro, Alta.AddDays(1), Baja: Alta.AddDays(1)),
            new ActoCentro("Restauracion", Centro, Alta.AddDays(2)),
            new ActoCentro("Directo", Guid.NewGuid(), Alta.AddDays(3), Centro),
            new ActoCentro("Restauracion", Centro, Enero.FinUtc));
        var sede = Sede(Alta, null);
        var enero = AltasDeCentro.Resolver(new MesAMedir(Enero, Enero.FinUtc), [sede], historia)!.Single();
        enero.AltaUtc.Should().Be(Alta);
        enero.Motivo.Should().Be(MotivoAltaCentro.ConActividad);
        var febrero = new MesCuadroDireccion(2027, 2);
        AltasDeCentro.Resolver(new MesAMedir(febrero, febrero.FinUtc), [sede], historia).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Varias_restauraciones_sin_cierre_solo_cobran_el_primer_mes_no_exento(bool conVisita)
    {
        var febrero = new MesCuadroDireccion(2027, 2);
        var marzo = new MesCuadroDireccion(2027, 3);
        var primera = febrero.InicioUtc;
        var segunda = primera.AddDays(3);
        var historia = Historia(
            new ActoCentro("Restauracion", Centro, primera),
            new ActoCentro("Directo", Guid.NewGuid(), primera.AddHours(1), conVisita ? Centro : Guid.NewGuid()),
            new ActoCentro("Baja", Centro, primera.AddDays(1), Baja: primera.AddDays(1)),
            new ActoCentro("Restauracion", Centro, segunda),
            new ActoCentro("Baja", Centro, segunda.AddDays(1), Baja: segunda.AddDays(1)),
            new ActoCentro("Restauracion", Centro, marzo.InicioUtc));
        var sede = Sede(Alta, null);
        var enFebrero = AltasDeCentro.Resolver(new MesAMedir(febrero, febrero.FinUtc), [sede], historia)!.Single();
        enFebrero.AltaUtc.Should().Be(primera);
        enFebrero.Motivo.Should().Be(conVisita ? MotivoAltaCentro.ConActividad : MotivoAltaCentro.SinActividad);
        var enMarzo = AltasDeCentro.Resolver(new MesAMedir(marzo, marzo.FinUtc), [sede], historia)!;
        enMarzo.Count(a => a.Cobrable).Should().Be(conVisita ? 0 : 1);
    }

    [Fact]
    public void El_cierre_distingue_Centros_con_igual_nombre_y_fecha_aunque_se_haya_purgado_la_actividad()
    {
        var exenta = Resultado(Historia());
        var otra = Guid.NewGuid();
        var cobrada = exenta with { CentroId = otra, Motivo = MotivoAltaCentro.ConActividad };
        var medida = new MedicionCuadroDireccion(0, 0, 0, 0, 2, 0, 0, [], new KpisDashboardDto(0, 0, 0, 0, 0, 0, 0, 0));
        var json = new FotoCierreMensual(medida, []) { AltasParaCobro = [exenta, cobrada] }.Serializar();
        var cierres = new CierresDeAltas(new Dictionary<(int, int), IReadOnlyList<AltaCentroDelMes>?>
        {
            [(2027, 1)] = FotoCierreMensual.Leer(json).AltasParaCobro,
        });
        var febrero = new MesCuadroDireccion(2027, 2);
        var historia = new ActividadDeCentros([
            new ActoCentro("Restauracion", otra, febrero.InicioUtc),
            new ActoCentro("Restauracion", Centro, febrero.InicioUtc),
        ], cierres: cierres);
        var sede = Sede(Alta, null);
        var resultado = AltasDeCentro.Resolver(new MesAMedir(febrero, febrero.FinUtc),
            [sede with { Id = otra }, sede], historia)!.Single();
        resultado.CentroId.Should().Be(Centro);
        resultado.Cobrable.Should().BeTrue();
    }

    [Fact]
    public void Las_fotos_antiguas_solo_dejan_pendiente_una_exencion_inequivoca()
    {
        var febrero = new MesCuadroDireccion(2027, 2);
        var exenta = new AltaCentroDelMes(ClienteEmpresarial, "Norte", Alta, MotivoAltaCentro.SinActividad);
        int Altas(IReadOnlyList<AltaCentroDelMes>? desglose)
        {
            var cierres = new CierresDeAltas(new Dictionary<(int, int), IReadOnlyList<AltaCentroDelMes>?>
            {
                [(2027, 1)] = desglose,
            });
            var historia = new ActividadDeCentros([new ActoCentro("Restauracion", Centro, febrero.InicioUtc)], cierres: cierres);
            return AltasDeCentro.Resolver(new MesAMedir(febrero, febrero.FinUtc), [Sede(Alta, null)], historia)!.Count;
        }

        Altas(null).Should().Be(0);
        Altas([exenta]).Should().Be(1);
        Altas([exenta, exenta with { Motivo = MotivoAltaCentro.ConActividad }]).Should().Be(0);
    }

    [Fact]
    public void La_baja_de_enero_guardada_en_febrero_cuenta_desde_su_fecha_efectiva()
    {
        var guardado = Enero.FinUtc.AddSeconds(2);
        var actividad = new ActividadDeCentros([
            Registro("Centro", new { CreadoEnUtc = Alta }, Centro, fecha: Alta),
            Registro("Centro", new { EliminadoEnUtc = Baja }, Centro, false, guardado),
            Registro("Centro", new { EstaEliminado = false }, Centro, false, guardado.AddDays(1)),
        ]);
        Resultado(actividad, Baja.AddTicks(-1)).Motivo.Should().Be(MotivoAltaCentro.Ordinaria);
        Resultado(actividad, Baja).Motivo.Should().Be(MotivoAltaCentro.SinActividad);
        actividad.Motivo(Sede(Alta, null), Enero.FinUtc, Enero.FinUtc).Should().Be(MotivoAltaCentro.SinActividad);
    }

    [Fact]
    public void Una_prioridad_anotada_en_otro_Centro_no_impide_la_exencion()
    {
        var otro = Guid.NewGuid();
        var historia = Historia(
            Registro("Mensaje", new { criterios = new { origen = "PrioridadValidacion", centroId = otro } }),
            Registro("SolicitudPrioridadDocumento", new { CentroId = otro }, fecha: Alta.AddDays(2)));
        Resultado(historia).Motivo.Should().Be(MotivoAltaCentro.SinActividad);
    }

    [Theory]
    [InlineData(true, 1, MotivoAltaCentro.ActividadDesconocida)]
    [InlineData(false, 0, MotivoAltaCentro.SinActividad)]
    public void La_baja_entre_salida_y_anotacion_solo_deja_duda_en_el_Centro_de_la_prioridad(
        bool mismoCentro, int unidades, MotivoAltaCentro motivo)
    {
        var centroId = mismoCentro ? Centro : Guid.NewGuid();
        var baja = Alta.AddHours(10).AddMinutes(1);
        var actividad = new ActividadDeCentros([
            Registro("Centro", new { CreadoEnUtc = Alta }, Centro, fecha: Alta),
            Registro("Mensaje", new { criterios = new { origen = "PrioridadValidacion", centroId } }, fecha: baja.AddMinutes(-1)),
            Registro("Centro", new { EliminadoEnUtc = baja }, Centro, false, baja),
            Registro("SolicitudPrioridadDocumento", new { CentroId = centroId }, fecha: baja.AddMinutes(1)),
        ]);
        var altas = AltasDeCentro.Resolver(new MesAMedir(Enero, Enero.FinUtc), [Sede(Alta, baja)], actividad)!;
        altas.Count(a => a.Cobrable).Should().Be(unidades);
        altas.Single().Motivo.Should().Be(motivo);
    }

    [Fact]
    public void Una_salida_fallida_tras_la_baja_no_invalida_una_prioridad_ya_anotada_en_otro_Centro()
    {
        var baja = Alta.AddDays(4);
        var otro = Guid.NewGuid();
        var actividad = new ActividadDeCentros([
            Registro("Centro", new { CreadoEnUtc = Alta }, Centro, fecha: Alta),
            Registro("Mensaje", new { criterios = new { origen = "PrioridadValidacion", centroId = otro } }),
            Registro("SolicitudPrioridadDocumento", new { CentroId = otro }, fecha: Alta.AddDays(2)),
            Registro("Centro", new { EliminadoEnUtc = baja }, Centro, false, baja),
            Registro("Mensaje", new { criterios = new { origen = "PrioridadValidacion", centroId = Centro, intento = "true" } },
                fecha: Alta.AddDays(9)),
        ]);
        actividad.Motivo(Sede(Alta, baja), Enero.FinUtc, Enero.FinUtc).Should().Be(MotivoAltaCentro.SinActividad);
    }

    [Theory]
    [InlineData(-1, true, MotivoAltaCentro.SinActividad)]
    [InlineData(0, true, MotivoAltaCentro.SinActividad)]
    [InlineData(1, true, MotivoAltaCentro.SinActividad)]
    [InlineData(-1, false, MotivoAltaCentro.ActividadDesconocida)]
    [InlineData(0, false, MotivoAltaCentro.ActividadDesconocida)]
    [InlineData(1, false, MotivoAltaCentro.ActividadDesconocida)]
    public void Solo_el_enlace_de_la_primera_salida_despeja_su_destino_sin_importar_el_orden(
        int segundos, bool enlazaPrimera, MotivoAltaCentro esperado)
    {
        var segunda = Alta.AddDays(9);
        var baja = Alta.AddDays(4);
        var envio1 = Guid.NewGuid();
        var envio2 = Guid.NewGuid();
        var reclamacion = Guid.NewGuid();
        var actividad = new ActividadDeCentros([
            Registro("Centro", new { CreadoEnUtc = Alta }, Centro, fecha: Alta),
            Registro("Mensaje", new { criterios = new { origen = "Reclamacion", envioReclamacionId = envio1 } }),
            Registro("Centro", new { EliminadoEnUtc = baja }, Centro, false, baja),
            Registro("Mensaje", new { criterios = new { origen = "Reclamacion", envioReclamacionId = envio2 } }, fecha: segunda),
            Registro("EnvioReclamacion", new { ReclamacionDocumentalId = reclamacion }, enlazaPrimera ? envio1 : envio2,
                false, segunda.AddSeconds(segundos)),
            Registro("ReclamacionDocumental", new { ClienteId = Guid.NewGuid() }, reclamacion, fecha: segunda.AddSeconds(segundos)),
        ]);
        actividad.Motivo(Sede(Alta, baja), Enero.FinUtc, Enero.FinUtc).Should().Be(esperado);
    }

    [Fact]
    public void Sin_evidencia_suficiente_se_cobra_y_se_indica_la_duda()
    {
        ActividadDeCentros[] casos =
        [
            new([]),
            Historia(Registro("ReclamacionDocumental", new { ClienteId = ClienteEmpresarial })),
            Historia(Registro("Mensaje", new { criterios = new { origen = "PrioridadValidacion" } })),
            Historia(Registro("Documento", new { ProyectoId = Guid.NewGuid() })),
            Historia(ActividadDeCentros.Extraer(new ActoAuditado("Visita", Guid.NewGuid(), Alta, true, "{"))),
        ];
        foreach (var actividad in casos)
        {
            var alta = Resultado(actividad);
            alta.Cobrable.Should().BeTrue();
            alta.Motivo.Should().Be(MotivoAltaCentro.ActividadDesconocida);
        }
    }

    [Fact]
    public void La_reclamacion_smtp_conserva_la_duda_solo_en_su_Cliente_empresarial()
    {
        var id = Guid.NewGuid();
        var envio = Guid.NewGuid();
        var buzon = Guid.NewGuid();
        var otraReclamacion = Guid.NewGuid();
        var actividad = new ActividadDeCentros(
        [
            Registro("Centro", new { CreadoEnUtc = Alta }, Centro, fecha: Alta),
            Registro("Mensaje", new { criterios = new { origen = "Reclamacion", envioReclamacionId = buzon } }),
            Registro("EnvioReclamacion", new { ReclamacionDocumentalId = otraReclamacion }, buzon, false, Alta.AddDays(2)),
            Registro("ReclamacionDocumental", new { ClienteId = Guid.NewGuid() }, otraReclamacion, fecha: Alta.AddDays(2)),
            Registro("EnvioReclamacion", new { _entregados = new[] { "***" } }, envio, false),
            Registro("EnvioReclamacion", new { ReclamacionDocumentalId = id }, envio, false, Alta.AddDays(3)),
            Registro("ReclamacionDocumental", new { ClienteId = ClienteEmpresarial }, id, fecha: Alta.AddDays(3)),
            Registro("Centro", new { EliminadoEnUtc = Baja }, Centro, false, Baja),
        ]);
        Resultado(actividad).Motivo.Should().Be(MotivoAltaCentro.ActividadDesconocida);
        var otro = Sede(Alta, Baja) with { ClienteEmpresarialId = Guid.NewGuid() };
        actividad.Motivo(otro, Baja, Enero.FinUtc).Should().Be(MotivoAltaCentro.SinActividad);
    }

    [Fact]
    public void Dos_tramos_solapados_no_duplican_un_alta_ni_funden_dos_Centros_con_los_mismos_datos_visibles()
    {
        var sede = Sede(Alta, null);
        var altas = AltasDeCentro.Resolver(new MesAMedir(Enero, Enero.FinUtc),
            [sede, sede with { Id = Guid.NewGuid() }, Sede(Alta.AddHours(3), null) with { Id = Guid.NewGuid() }], new ActividadDeCentros([]));
        var enTramos = ValoracionOperadorCae.EnTramos(altas,
            [new(Alta, Alta.AddHours(2)), new(Alta, Alta.AddHours(3))]);
        var medida = new MedicionCuadroDireccion(0, 0, 0, 0, 3, 0, 0, [], new KpisDashboardDto(0, 0, 0, 0, 0, 0, 0, 0));
        var tarifa = new TarifaOperadorCaeDto(Guid.NewGuid(), ConceptoTarifaOperadorCae.CentroNuevo, 25m, "EUR", true, Alta);
        var linea = ValoracionOperadorCae.Valorar(medida, tarifa.PropietarioTenantId, [tarifa], Baja, enTramos).Single();
        linea.Unidades.Should().Be(2);
        linea.Importe.Should().Be(50m);
    }

    [Fact]
    public void El_cierre_conserva_el_bruto_y_valora_la_fecha_del_alta_aunque_la_baja_quede_fuera_del_tramo()
    {
        var tenant = Guid.NewGuid();
        var exenta = Resultado(Historia());
        var dudosa = Resultado(new ActividadDeCentros([])) with { AltaUtc = Alta.AddHours(1) };
        var medida = new MedicionCuadroDireccion(0, 0, 0, 0, 3, 0, 0, [], new KpisDashboardDto(0, 0, 0, 0, 0, 0, 0, 0));
        var cierre = new FotoCierreMensual(medida, [])
        {
            AltasParaCobro = [exenta, dudosa, dudosa with { AltaUtc = Alta.AddDays(1) }],
        };
        var foto = FotoCierreMensual.Leer(cierre.Serializar());
        var tarifa = new TarifaOperadorCaeDto(tenant, ConceptoTarifaOperadorCae.CentroNuevo, 23m, "EUR", true, Alta);
        decimal Importe(IReadOnlyList<AltaCentroDelMes>? altas) =>
            ValoracionOperadorCae.Valorar(foto.Medicion, tenant, [tarifa], Baja, altas).Single().Importe;
        foto.Medicion.AltasCentros.Should().Be(3);
        Importe(foto.AltasParaCobro).Should().Be(46m);
        var tramo = ValoracionOperadorCae.EnTramos(foto.AltasParaCobro, [new TramoDeVigencia(Alta, Alta.AddDays(1))]);
        Importe(tramo).Should().Be(23m);
        Importe(null).Should().Be(69m);
    }
}
