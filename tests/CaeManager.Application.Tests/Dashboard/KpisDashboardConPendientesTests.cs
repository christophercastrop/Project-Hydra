using CaeManager.Application.Centros;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Application.Tests.Reportes;
using CaeManager.Application.Visitas;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Proyectos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Visitas;
using FluentAssertions;

namespace CaeManager.Application.Tests.Dashboard;

public class KpisDashboardConPendientesTests
{
    [Theory]
    [InlineData(EstadoAcreditacion.PendienteDeSubir, true)]
    [InlineData(EstadoAcreditacion.Subida, true)]
    [InlineData(EstadoAcreditacion.Rechazada, true)]
    [InlineData(EstadoAcreditacion.Aceptada, false)]
    public async Task Inicio_recibe_los_pendientes_del_motor_real_aunque_el_documento_este_al_dia(
        EstadoAcreditacion estado, bool pendientes)
    {
        var mundo = new MundoAcreditaciones();
        var centro = mundo.Centro();
        var trabajador = mundo.Trabajador();
        var tipo = mundo.Tipo(RequisitoDocumental.Si);
        mundo.Requisito(tipo, centro, incluido: true);
        mundo.Asignacion(trabajador, centro);
        var documento = mundo.DocumentoDe(trabajador, tipo);
        var canal = mundo.AccesoPlataforma(centro);
        var acreditacion = new AcreditacionDocumentoPlataforma(documento.Id, canal.Id);
        if (estado == EstadoAcreditacion.Subida) acreditacion.MarcarSubida();
        if (estado == EstadoAcreditacion.Aceptada) acreditacion.MarcarAceptada(VigenciaEnPlataforma.NoVenceAqui);
        if (estado == EstadoAcreditacion.Rechazada)
            acreditacion.Rechazar(CausaRechazoAcreditacion.Ilegible, "Firma ilegible", DateTime.UtcNow);
        mundo.DocumentosContexto.ListaAcreditacionesDocumentoPlataforma.Add(acreditacion);

        var kpis = await Handler(mundo, new AlcanceDatosServiceFalso()).Handle(new ObtenerKpisDashboardQuery(), CancellationToken.None);

        kpis.DocumentosVigentes.Should().Be(1, "control: el documento está al día en TALVEG");
        kpis.TienePendientesDocumentales.Should().Be(pendientes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_evento_suma_su_requisito_adicional_y_no_duplica_el_que_ya_exige_el_Centro(bool conAsignacion)
    {
        var mundo = new MundoAcreditaciones();
        var centro = mundo.Centro();
        var trabajador = mundo.Trabajador();
        if (conAsignacion) mundo.Asignacion(trabajador, centro);
        var comun = mundo.Tipo(RequisitoDocumental.Si);
        var adicional = mundo.Tipo(RequisitoDocumental.No, nombre: "Solo del evento");
        mundo.DocumentoDe(trabajador, comun);
        var hoy = DiaDeNegocio.Hoy();
        var evento = Proyecto.Crear(centro.ClienteId, centro.Id, "Evento Demo", hoy.AddDays(-1), hoy.AddDays(30), null, TipoProyecto.Evento);
        var proyectos = new ProyectosQueryContextFalso();
        proyectos.ListaProyectos.Add(evento);
        proyectos.ListaProyectosTecnicos.Add(new ProyectoTecnico(evento.Id, trabajador.Id, hoy.AddDays(-1)));
        proyectos.ListaProyectosRequisitos.Add(new ProyectoRequisito(evento.Id, comun.Id));
        proyectos.ListaProyectosRequisitos.Add(new ProyectoRequisito(evento.Id, adicional.Id));

        var kpis = await Handler(mundo, new AlcanceDatosServiceFalso(), proyectos: proyectos)
            .Handle(new ObtenerKpisDashboardQuery(), CancellationToken.None);

        kpis.Fraccion.Should().Be(new FraccionCumplimiento(1, 2));
    }

    /// <summary>Lo que un Centro exige y falta cuenta en contra aunque todos los documentos subidos estén al día.</summary>
    [Fact]
    public async Task Un_documento_exigido_que_falta_baja_el_porcentaje_aunque_todo_lo_subido_este_al_dia()
    {
        var mundo = new MundoAcreditaciones();
        var centro = mundo.Centro();
        var conDocumento = mundo.Trabajador();
        var sinDocumento = mundo.TrabajadorDeSubcontrata("00000000T");
        var tipo = mundo.Tipo(RequisitoDocumental.Si);
        mundo.Asignacion(conDocumento, centro);
        mundo.Asignacion(sinDocumento, centro);
        mundo.DocumentoDe(conDocumento, tipo);

        var kpis = await Handler(mundo, new AlcanceDatosServiceFalso()).Handle(new ObtenerKpisDashboardQuery(), CancellationToken.None);

        kpis.DocumentosDeTrabajador.Should().Be(1, "control: todo lo subido es un documento al día");
        kpis.Fraccion.Should().Be(new FraccionCumplimiento(1, 2));
        kpis.TasaCumplimientoDocumental.Should().Be(50);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_Empresa_con_documento_vencido_y_sin_Centros_informa_pendientes_solo_si_es_visible(bool visible)
    {
        var mundo = new MundoAcreditaciones();
        var empresa = new Empresa("Empresa propia");
        var empresas = new EmpresasQueryContextFalso();
        empresas.ListaEmpresas.Add(empresa);
        var tipo = mundo.Tipo(RequisitoDocumental.Si, AmbitoAplicacion.Empresa);
        mundo.DocumentosContexto.ListaDocumentos.Add(Documento.DeEmpresa(empresa.Id, tipo.Id,
            DiaDeNegocio.Hoy().AddYears(-1), VigenciaDocumento.VenceEl(DiaDeNegocio.Hoy().AddDays(-1))));
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            empresaIdsVisibles: visible ? [empresa.Id] : []);

        var kpis = await Handler(mundo, alcance, empresas).Handle(new ObtenerKpisDashboardQuery(), CancellationToken.None);

        kpis.Centros.Should().Be(0);
        kpis.TrabajadoresActivos.Should().Be(0);
        kpis.TienePendientesDocumentales.Should().Be(visible);
    }

    /// <summary>
    /// Próximo es el umbral «todavía no urgente» que la cola de trabajo deja fuera (ObtenerBandejaGestorQuery) y que la tasa
    /// cuenta como al día: con él, Inicio decía «Hay pendientes» bajo «Nada pendiente ahora mismo» (revisión 1:1 del
    /// 2026-11-09). Urgente y Vencido sí son pendientes. Umbrales del arnés: ámbar 30 días, rojo 7.
    /// </summary>
    [Theory]
    [InlineData(10, false)]
    [InlineData(3, true)]
    [InlineData(-1, true)]
    public async Task Un_documento_de_Empresa_es_pendiente_cuando_es_urgente_o_vencido_y_no_cuando_es_proximo(int dias, bool pendiente)
    {
        var mundo = new MundoAcreditaciones();
        var empresa = new Empresa("Talleres Aurora");
        var empresas = new EmpresasQueryContextFalso();
        empresas.ListaEmpresas.Add(empresa);
        var tipo = mundo.Tipo(RequisitoDocumental.Si, AmbitoAplicacion.Empresa);
        mundo.DocumentosContexto.ListaDocumentos.Add(Documento.DeEmpresa(empresa.Id, tipo.Id,
            DiaDeNegocio.Hoy().AddYears(-1), VigenciaDocumento.VenceEl(DiaDeNegocio.Hoy().AddDays(dias))));

        var kpis = await Handler(mundo, new AlcanceDatosServiceFalso(), empresas)
            .Handle(new ObtenerKpisDashboardQuery(), CancellationToken.None);

        (kpis.DocumentosEmpresaProximos + kpis.DocumentosEmpresaUrgentes + kpis.DocumentosEmpresaVencidos)
            .Should().Be(1, "control: el documento entra en la selección de Alertas en el estado que toca");
        kpis.TienePendientesDocumentales.Should().Be(pendiente);
    }

    /// <summary>
    /// El mismo corte en el Centro de Trabajo: un Centro cuyo peor documento exigido está Próximo no es un pendiente; uno
    /// Urgente o Vencido, sí.
    /// </summary>
    [Theory]
    [InlineData(10, false)]
    [InlineData(3, true)]
    [InlineData(-1, true)]
    public async Task Un_Centro_es_pendiente_cuando_su_documentacion_es_urgente_o_vencida_y_no_cuando_es_proxima(int dias, bool pendiente)
    {
        var mundo = new MundoAcreditaciones();
        var centro = mundo.Centro();
        var trabajador = mundo.Trabajador();
        var tipo = mundo.Tipo(RequisitoDocumental.Si);
        mundo.Requisito(tipo, centro, incluido: true);
        mundo.Asignacion(trabajador, centro);
        mundo.DocumentosContexto.ListaDocumentos.Add(Documento.DeTrabajador(trabajador.Id, tipo.Id,
            DiaDeNegocio.Hoy().AddYears(-1), VigenciaDocumento.VenceEl(DiaDeNegocio.Hoy().AddDays(dias))));

        var kpis = await Handler(mundo, new AlcanceDatosServiceFalso()).Handle(new ObtenerKpisDashboardQuery(), CancellationToken.None);

        (kpis.DocumentosProximos + kpis.DocumentosUrgentes + kpis.DocumentosVencidos)
            .Should().Be(1, "control: el documento entra en la tasa en el estado que toca");
        kpis.CentrosBloqueados.Should().Be(0, "control: sin plataforma el Centro no se bloquea");
        kpis.TienePendientesDocumentales.Should().Be(pendiente);
    }

    [Fact]
    public async Task Los_documentos_vencidos_de_una_Empresa_dada_de_baja_no_son_un_pendiente_sin_fila_en_Mi_trabajo()
    {
        // La Empresa eliminada no sale en el contexto (filtro global), pero sus Documentos siguen en la base: sin la
        // misma exigencia que Alertas, un Administrador vería "hay pendientes" sin ninguna fila que lo explique.
        var mundo = new MundoAcreditaciones();
        var tipo = mundo.Tipo(RequisitoDocumental.Si, AmbitoAplicacion.Empresa);
        mundo.DocumentosContexto.ListaDocumentos.Add(Documento.DeEmpresa(Guid.NewGuid(), tipo.Id,
            DiaDeNegocio.Hoy().AddYears(-1), VigenciaDocumento.VenceEl(DiaDeNegocio.Hoy().AddDays(-1))));

        var kpis = await Handler(mundo, new AlcanceDatosServiceFalso()).Handle(new ObtenerKpisDashboardQuery(), CancellationToken.None);

        kpis.TienePendientesDocumentales.Should().BeFalse();
    }

    [Theory]
    [InlineData(31)]
    [InlineData(60)]
    public async Task Los_documentos_de_Empresa_vigentes_cuentan_sin_crear_pendientes_ni_entrar_en_la_tasa(int dias)
    {
        var mundo = new MundoAcreditaciones();
        var empresa = new Empresa("Talleres Aurora");
        var empresas = new EmpresasQueryContextFalso();
        empresas.ListaEmpresas.Add(empresa);
        var tipo = mundo.Tipo(RequisitoDocumental.Si, AmbitoAplicacion.Empresa);
        for (var i = 0; i < 2; i++)
            mundo.DocumentosContexto.ListaDocumentos.Add(Documento.DeEmpresa(empresa.Id, tipo.Id,
                DiaDeNegocio.Hoy(), VigenciaDocumento.VenceEl(DiaDeNegocio.Hoy().AddDays(dias))));

        var kpis = await Handler(mundo, new AlcanceDatosServiceFalso(), empresas)
            .Handle(new ObtenerKpisDashboardQuery(), CancellationToken.None);

        kpis.DocumentosEmpresaVigentes.Should().Be(2);
        kpis.DocumentosVigentes.Should().Be(0);
        kpis.Fraccion.Requeridos.Should().Be(0);
        kpis.TienePendientesDocumentales.Should().BeFalse();
        kpis.DocumentosEmpresaProximos.Should().Be(0);
        kpis.DocumentosEmpresaUrgentes.Should().Be(0);
        kpis.DocumentosEmpresaVencidos.Should().Be(0);
    }

    [Fact]
    public async Task Los_vigentes_de_Empresa_excluyen_documentos_eliminados_sustituidos_Empresas_de_baja_y_fuera_de_visibilidad()
    {
        var mundo = new MundoAcreditaciones();
        var empresa = new Empresa("Talleres Aurora");
        var oculta = new Empresa("Montajes Brisa");
        var empresas = new EmpresasQueryContextFalso();
        empresas.ListaEmpresas.AddRange([empresa, oculta]);
        var tipo = mundo.Tipo(RequisitoDocumental.Si, AmbitoAplicacion.Empresa);
        Documento Agregar(Guid empresaId)
        {
            var documento = Documento.DeEmpresa(empresaId, tipo.Id, DiaDeNegocio.Hoy(),
                VigenciaDocumento.VenceEl(DiaDeNegocio.Hoy().AddDays(60)));
            mundo.DocumentosContexto.ListaDocumentos.Add(documento);
            return documento;
        }
        var vigente = Agregar(empresa.Id);
        Agregar(empresa.Id).MarcarComoEliminado(Guid.NewGuid());
        Agregar(empresa.Id).SustituirPor(vigente, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
        // La Empresa dada de baja no está en el contexto por el filtro global; sus Documentos se conservan.
        var empresaDeBajaId = Guid.NewGuid();
        Agregar(empresaDeBajaId);
        Agregar(oculta.Id);
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsVisibles: [empresa.Id, empresaDeBajaId]);

        var kpis = await Handler(mundo, alcance, empresas).Handle(new ObtenerKpisDashboardQuery(), CancellationToken.None);

        kpis.DocumentosEmpresaVigentes.Should().Be(1);
        kpis.TienePendientesDocumentales.Should().BeFalse();
    }

    /// <summary>El voluntario sin actividad en curso está inactivo: no se le cuenta como bloqueado.</summary>
    [Theory]
    [InlineData(TipoContratacion.Voluntario, 0)]
    [InlineData(TipoContratacion.CuentaAjena, 1)]
    public async Task Un_voluntario_inactivo_no_cuenta_como_trabajador_bloqueado(TipoContratacion contratacion, int bloqueados)
    {
        var mundo = new MundoAcreditaciones();
        var centro = mundo.Centro();
        var trabajador = mundo.Trabajador();
        trabajador.CambiarTipoContratacion(contratacion);
        var tipo = mundo.Tipo(RequisitoDocumental.Si);
        mundo.TiposDocumentoContexto.ListaTiposDocumentoCentros.Add(
            new TipoDocumentoCentro(tipo.Id, centro.Id, incluido: true, bloqueaAcceso: true));
        mundo.Asignacion(trabajador, centro);

        // Control: un voluntario con un Evento sin terminar está activo y sí cuenta.
        var activo = mundo.Trabajador();
        activo.CambiarTipoContratacion(TipoContratacion.Voluntario);
        mundo.Asignacion(activo, centro);
        var hoy = DiaDeNegocio.Hoy();
        var evento = Proyecto.Crear(centro.ClienteId, centro.Id, "Evento Demo", hoy.AddDays(-1), hoy.AddDays(30), null, TipoProyecto.Evento);
        var proyectos = new ProyectosQueryContextFalso();
        proyectos.ListaProyectos.Add(evento);
        proyectos.ListaProyectosTecnicos.Add(new ProyectoTecnico(evento.Id, activo.Id, hoy.AddDays(-1)));

        var kpis = await Handler(mundo, new AlcanceDatosServiceFalso(), proyectos: proyectos)
            .Handle(new ObtenerKpisDashboardQuery(), CancellationToken.None);

        kpis.TrabajadoresBloqueados.Should().Be(bloqueados + 1);
    }

    // Cuatro años justos: sumar 48 meses devuelve siempre el mismo día, también un 29 de febrero.
    private const int MesesDelCentro = 48;

    private static Documento VenceEnElCentro(MundoAcreditaciones mundo, TipoDocumento tipo, int dias, VigenciaDocumento propia, Guid? empresaId = null)
    {
        var emision = DiaDeNegocio.Hoy().AddDays(dias).AddMonths(-MesesDelCentro);
        var documento = empresaId is { } empresa
            ? Documento.DeEmpresa(empresa, tipo.Id, emision, propia)
            : Documento.DeTrabajador(mundo.TrabajadoresContexto.ListaTrabajadores[0].Id, tipo.Id, emision, propia);
        mundo.DocumentosContexto.ListaDocumentos.Add(documento);
        return documento;
    }

    private static (MundoAcreditaciones Mundo, TipoDocumento Tipo, Guid TrabajadorId, Guid CentroId) ConCentroQueAdelanta()
    {
        var mundo = new MundoAcreditaciones();
        var centro = mundo.Centro();
        var trabajador = mundo.Trabajador();
        var tipo = mundo.Tipo(RequisitoDocumental.Si);
        mundo.TiposDocumentoContexto.ListaTiposDocumentoCentros.Add(
            new TipoDocumentoCentro(tipo.Id, centro.Id, periodicidadEspecialMeses: MesesDelCentro));
        mundo.Asignacion(trabajador, centro);
        return (mundo, tipo, trabajador.Id, centro.Id);
    }

    [Theory]
    [InlineData(true, 1, 50)]
    [InlineData(false, 0, 100)]
    public async Task Un_documento_vencido_en_un_Centro_visible_deja_de_estar_al_dia(bool centroVisible, int vencidos, int tasa)
    {
        var (mundo, tipo, trabajadorId, centroId) = ConCentroQueAdelanta();
        VenceEnElCentro(mundo, tipo, dias: -1, VigenciaDocumento.VenceEl(DiaDeNegocio.Hoy().AddYears(1)));
        mundo.DocumentoDe(mundo.TrabajadoresContexto.ListaTrabajadores[0], mundo.Tipo(RequisitoDocumental.Si, nombre: "Sin periodicidad"));
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: [trabajadorId], empresaIdsVisibles: [],
            centroIdsVisibles: centroVisible ? [centroId] : []);

        var kpis = await Handler(mundo, alcance).Handle(new ObtenerKpisDashboardQuery(), CancellationToken.None);

        kpis.DocumentosVencidos.Should().Be(vencidos);
        kpis.DocumentosVigentes.Should().Be(2 - vencidos, "se mueve de estado, no se cuenta dos veces");
        kpis.TasaCumplimientoDocumental.Should().Be(tasa);
        kpis.SinDatos.Should().Be(!centroVisible);
        kpis.Fraccion.Requeridos.Should().Be(centroVisible ? 2 : 0);
        kpis.DocumentosVencidosPorFechaPropia.Should().Be(0, "solo lo da por vencido el Centro: /documentos no lo filtraría");
    }

    [Fact]
    public async Task Un_documento_vencido_por_su_propia_fecha_cuenta_para_el_filtro_de_documentos()
    {
        var (mundo, tipo, _, _) = ConCentroQueAdelanta();
        VenceEnElCentro(mundo, tipo, dias: 400, VigenciaDocumento.VenceEl(DiaDeNegocio.Hoy().AddDays(-1)));

        var kpis = await Handler(mundo, new AlcanceDatosServiceFalso()).Handle(new ObtenerKpisDashboardQuery(), CancellationToken.None);

        kpis.DocumentosVencidosPorFechaPropia.Should().Be(1);
    }

    [Theory]
    [InlineData(-1, 1, 0, 0, 0)]
    [InlineData(3, 0, 1, 1, 0)]
    [InlineData(20, 0, 1, 0, 1)]
    public async Task La_fecha_de_un_Centro_avisa_de_un_documento_sin_confirmar_pero_no_lo_pone_al_dia(
        int dias, int vencidos, int sinConfirmar, int urgentesComoEnAlertas, int proximosComoEnAlertas)
    {
        var (mundo, tipo, _, _) = ConCentroQueAdelanta();
        VenceEnElCentro(mundo, tipo, dias, VigenciaDocumento.SinConfirmar);

        var kpis = await Handler(mundo, new AlcanceDatosServiceFalso()).Handle(new ObtenerKpisDashboardQuery(), CancellationToken.None);

        kpis.DocumentosVencidos.Should().Be(vencidos);
        kpis.DocumentosSinConfirmar.Should().Be(sinConfirmar);
        kpis.UrgentesComoEnAlertas.Should().Be(urgentesComoEnAlertas);
        kpis.ProximosComoEnAlertas.Should().Be(proximosComoEnAlertas);
        kpis.DocumentosDeTrabajador.Should().Be(vencidos + sinConfirmar);
        kpis.Fraccion.Should().Be(new FraccionCumplimiento(0, 1));
        kpis.TasaCumplimientoDocumental.Should().Be(0);
    }

    /// <summary>
    /// Un documento que se acerca al vencimiento que le pone un Centro solo puede bajar la tasa. Con uno sin confirmar es donde podría
    /// subir: si la fecha del Centro lo pusiera al día, entraría en el numerador justo al empezar a avisar.
    /// </summary>
    [Theory]
    [InlineData(true, 100)]
    [InlineData(false, 50)]
    public async Task Acercarse_al_vencimiento_en_un_Centro_nunca_sube_el_porcentaje(bool conFechaPropia, int tasaLejos)
    {
        var tasas = new List<int>();
        foreach (var dias in new[] { 60, 31, 30, 8, 7, 1, 0, -1 })
        {
            var (mundo, tipo, _, _) = ConCentroQueAdelanta();
            VenceEnElCentro(mundo, tipo, dias,
                conFechaPropia ? VigenciaDocumento.VenceEl(DiaDeNegocio.Hoy().AddYears(1)) : VigenciaDocumento.SinConfirmar);
            mundo.DocumentoDe(mundo.TrabajadoresContexto.ListaTrabajadores[0], mundo.Tipo(RequisitoDocumental.Si, nombre: "Sin periodicidad"));
            tasas.Add((await Handler(mundo, new AlcanceDatosServiceFalso()).Handle(new ObtenerKpisDashboardQuery(), CancellationToken.None))
                .TasaCumplimientoDocumental);
        }

        tasas.Should().BeInDescendingOrder();
        tasas[0].Should().Be(tasaLejos);
        tasas[^1].Should().Be(50, "ya vencido en el Centro, uno de los dos no está al día");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_documento_de_Empresa_vencido_en_un_Centro_cuenta_como_vencido_fuera_de_la_tasa(bool conFechaPropia)
    {
        var mundo = new MundoAcreditaciones();
        var empresa = new Empresa("Talleres Aurora");
        var empresas = new EmpresasQueryContextFalso();
        empresas.ListaEmpresas.Add(empresa);
        var tipo = mundo.Tipo(RequisitoDocumental.Si, AmbitoAplicacion.Empresa);
        mundo.TiposDocumentoContexto.ListaTiposDocumentoCentros.Add(
            new TipoDocumentoCentro(tipo.Id, mundo.Centro(empresaId: empresa.Id).Id, periodicidadEspecialMeses: MesesDelCentro));
        VenceEnElCentro(mundo, tipo, dias: -1,
            conFechaPropia ? VigenciaDocumento.VenceEl(DiaDeNegocio.Hoy().AddYears(1)) : VigenciaDocumento.SinConfirmar, empresa.Id);

        var kpis = await Handler(mundo, new AlcanceDatosServiceFalso(), empresas).Handle(new ObtenerKpisDashboardQuery(), CancellationToken.None);

        kpis.DocumentosEmpresaVencidos.Should().Be(1);
        kpis.DocumentosEmpresaVigentes.Should().Be(0);
        kpis.TienePendientesDocumentales.Should().BeTrue();
        kpis.Fraccion.Requeridos.Should().Be(0);
    }

    /// <summary>
    /// El recuento de documentos de Empresa es solo de las que se ven. El Centro, que sí se ve, está Vencido por ese documento
    /// tanto si venció por su fecha como si venció por el plazo del Centro, y eso es un pendiente.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_Centro_no_hace_contar_el_documento_de_una_Empresa_fuera_del_alcance(bool vencidoPorSuFecha)
    {
        var mundo = new MundoAcreditaciones();
        var empresa = new Empresa("Talleres Aurora");
        var empresas = new EmpresasQueryContextFalso();
        empresas.ListaEmpresas.Add(empresa);
        var tipo = mundo.Tipo(RequisitoDocumental.Si, AmbitoAplicacion.Empresa);
        var centro = mundo.Centro(empresaId: empresa.Id);
        mundo.TiposDocumentoContexto.ListaTiposDocumentoCentros.Add(
            new TipoDocumentoCentro(tipo.Id, centro.Id, periodicidadEspecialMeses: MesesDelCentro));
        VenceEnElCentro(mundo, tipo, dias: -1,
            VigenciaDocumento.VenceEl(vencidoPorSuFecha ? DiaDeNegocio.Hoy().AddDays(-1) : DiaDeNegocio.Hoy().AddYears(1)), empresa.Id);
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsVisibles: [], centroIdsVisibles: [centro.Id]);

        var kpis = await Handler(mundo, alcance, empresas).Handle(new ObtenerKpisDashboardQuery(), CancellationToken.None);

        kpis.DocumentosEmpresaVencidos.Should().Be(0);
        kpis.TienePendientesDocumentales.Should().BeTrue("el Centro visible está Vencido");
    }

    [Theory]
    [InlineData(true, false, 1, 2)]
    [InlineData(true, true, 2, 2)]
    [InlineData(false, false, 1, 1)]
    [InlineData(false, true, 1, 1)]
    public async Task El_requisito_de_Empresa_por_subcontratacion_exige_el_vinculo_visible_en_ese_Centro(
        bool visible, bool cubierto, int alDia, int requeridos)
    {
        var mundo = new MundoAcreditaciones();
        var centro = mundo.Centro();
        var persona = mundo.TrabajadorDeSubcontrata();
        mundo.Asignacion(persona, centro);
        mundo.DocumentoDe(persona, mundo.Tipo(RequisitoDocumental.Si));
        var tipo = mundo.Tipo(RequisitoDocumental.Si, AmbitoAplicacion.Empresa, "De Empresa");
        if (cubierto) mundo.DocumentoDeEmpresa(tipo);
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [centro.ClienteId],
            centroIdsVisibles: [centro.Id], trabajadorIdsVisibles: [persona.Id], empresaIdsVisibles: [centro.EmpresaId],
            subcontrataIdsVisibles: visible ? [mundo.EmpresaId] : []);
        var handler = Handler(mundo, cartera);
        var inicio = await handler.Handle(new ObtenerKpisDashboardQuery { IncluirExigiblesDeInicio = true }, CancellationToken.None);
        var outbound = await handler.Handle(new ObtenerKpisDashboardQuery(), CancellationToken.None);

        inicio.ExigiblesDeInicio.Should().Be(new FraccionCumplimiento(alDia, requeridos));
        outbound.Fraccion.Should().Be(inicio.ExigiblesDeInicio);
        outbound.ExigiblesPorCentro![centro.Id].Should().Be(outbound.Fraccion);
    }

    [Fact]
    public async Task La_visibilidad_por_subcontratacion_no_se_extiende_a_otra_relacion_de_la_misma_Empresa()
    {
        var mundo = new MundoAcreditaciones();
        var uno = mundo.Centro();
        var dos = mundo.Centro("Segundo");
        var directo = mundo.Trabajador();
        var deSubcontrata = mundo.TrabajadorDeSubcontrata();
        mundo.Asignacion(directo, uno);
        mundo.Asignacion(deSubcontrata, dos);
        mundo.Tipo(RequisitoDocumental.Si, AmbitoAplicacion.Empresa, "De Empresa");
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [uno.ClienteId, dos.ClienteId],
            centroIdsVisibles: [uno.Id, dos.Id], trabajadorIdsVisibles: [directo.Id, deSubcontrata.Id],
            empresaIdsVisibles: [uno.EmpresaId, dos.EmpresaId], subcontrataIdsVisibles: [mundo.EmpresaId]);
        var kpis = await Handler(mundo, cartera).Handle(new ObtenerKpisDashboardQuery(), CancellationToken.None);

        kpis.Fraccion.Should().Be(new FraccionCumplimiento(0, 1));
        kpis.ExigiblesPorCentro!.Keys.Should().Equal(dos.Id);
    }

    [Theory]
    [InlineData(true, 3)]
    [InlineData(false, 2)]
    public async Task El_anillo_cuenta_los_requisitos_visibles_aunque_falten_y_descarta_los_voluntarios(bool empresaVisible, int total)
    {
        var mundo = new MundoAcreditaciones();
        var centro = mundo.Centro(empresaId: mundo.EmpresaId);
        var ana = mundo.Trabajador();
        mundo.Asignacion(ana, centro);
        mundo.Asignacion(ana, mundo.Centro("Fuera de cartera"));
        mundo.Asignacion(mundo.Trabajador("00000000T"), centro);
        mundo.DocumentoDe(ana, mundo.Tipo(RequisitoDocumental.Si));
        mundo.DocumentoDe(ana, mundo.Tipo(RequisitoDocumental.No, nombre: "Voluntario"));
        mundo.Tipo(RequisitoDocumental.Si, nombre: "Falta");
        mundo.Tipo(RequisitoDocumental.Si, AmbitoAplicacion.Empresa, "De Empresa");
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [centro.ClienteId],
            centroIdsVisibles: [centro.Id], trabajadorIdsVisibles: [ana.Id], empresaIdsVisibles: empresaVisible ? [mundo.EmpresaId] : []);

        var kpis = await Handler(mundo, cartera).Handle(
            new ObtenerKpisDashboardQuery { IncluirExigiblesDeInicio = true }, CancellationToken.None);

        kpis.ExigiblesDeInicio.Should().Be(new FraccionCumplimiento(1, total));
        kpis.Fraccion.Should().Be(kpis.ExigiblesDeInicio);
        kpis.TasaCumplimientoDocumental.Should().Be(empresaVisible ? 33 : 50);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sin_documentos_el_recuento_de_faltantes_y_el_anillo_respetan_la_misma_cartera_de_Trabajadores(bool incluirAnillo)
    {
        var mundo = new MundoAcreditaciones();
        var centro = mundo.Centro();
        var ana = mundo.Trabajador();
        mundo.Asignacion(ana, centro);
        mundo.Asignacion(mundo.Trabajador("00000000T"), centro);
        mundo.Tipo(RequisitoDocumental.Si);
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [centro.ClienteId],
            centroIdsVisibles: [centro.Id], trabajadorIdsVisibles: [ana.Id]);

        var kpis = await Handler(mundo, cartera).Handle(
            new ObtenerKpisDashboardQuery { IncluirExigiblesDeInicio = incluirAnillo }, CancellationToken.None);

        kpis.ParesExigidosSinDocumento.Should().Be(1);
        kpis.Fraccion.Should().Be(new FraccionCumplimiento(0, 1));
        kpis.ExigiblesDeInicio.Should().Be(incluirAnillo ? new FraccionCumplimiento(0, 1) : null);
    }

    [Fact]
    public async Task El_anillo_respeta_el_vencimiento_adelantado_por_el_Centro_de_Trabajo()
    {
        var (mundo, tipo, _, _) = ConCentroQueAdelanta();
        VenceEnElCentro(mundo, tipo, -1, VigenciaDocumento.VenceEl(DiaDeNegocio.Hoy().AddYears(1)));

        var kpis = await Handler(mundo, new AlcanceDatosServiceFalso()).Handle(
            new ObtenerKpisDashboardQuery { IncluirExigiblesDeInicio = true }, CancellationToken.None);

        kpis.ExigiblesDeInicio.Should().Be(new FraccionCumplimiento(0, 1));
    }

    internal static ObtenerKpisDashboardQueryHandler Handler(MundoAcreditaciones mundo, AlcanceDatosServiceFalso alcance,
        EmpresasQueryContextFalso? empresas = null, ProyectosQueryContextFalso? proyectos = null)
    {
        var configuracion = new ConfiguracionQueryContextFalso();
        configuracion.ListaParametrosSistema.Add(new ParametroSistema(30, 7));
        empresas ??= new EmpresasQueryContextFalso();
        proyectos ??= new ProyectosQueryContextFalso();
        var calculo = new CalculoEstadoCentroService(mundo.CentrosContexto, mundo.DocumentosContexto,
            mundo.TiposDocumentoContexto, mundo.TrabajadoresContexto, mundo.AsignacionesContexto,
            configuracion, empresas, proyectos, proyectos);
        var acceso = new EvaluacionDeAccesoPorCentroService(mundo.CentrosContexto, mundo.TiposDocumentoContexto,
            mundo.TrabajadoresContexto, mundo.AsignacionesContexto, mundo.DocumentosContexto, alcance);
        return new ObtenerKpisDashboardQueryHandler(mundo.CentrosContexto, configuracion,
            mundo.DocumentosContexto, mundo.TrabajadoresContexto, new VisitasVacias(), alcance, calculo, acceso,
            empresas, mundo.TiposDocumentoContexto, proyectos, mundo.AsignacionesContexto);
    }

    private sealed class VisitasVacias : IVisitasQueryContext
    {
        public IQueryable<Visita> Visitas => new TestAsyncQueryable<Visita>(Array.Empty<Visita>().AsQueryable());
        public IQueryable<VisitaTrabajador> VisitasTrabajadores =>
            new TestAsyncQueryable<VisitaTrabajador>(Array.Empty<VisitaTrabajador>().AsQueryable());
    }
}
