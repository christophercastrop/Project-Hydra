using CaeManager.Application.Documentos;
using CaeManager.Application.Alertas;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Contactos;
using CaeManager.Application.Reclamaciones;
using CaeManager.Application.Reclamaciones.Commands.EnviarReclamacion;
using CaeManager.Application.Reclamaciones.Commands.EnviarReclamacionEmpresaEmpleadora;
using CaeManager.Application.Reclamaciones.Commands.PrepararVistaPreviaReclamacion;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacion;
using CaeManager.Application.Reclamaciones.Queries.ObtenerLoteReclamacionPorFiltro;
using CaeManager.Application.Reclamaciones.Queries.ObtenerReclamacionAEmpresaEmpleadora;
using CaeManager.Application.Reclamaciones.Queries.ObtenerUltimaReclamacionCliente;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Empresas;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Application.Tests.Reportes;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Contactos;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Proyectos;
using CaeManager.Domain.Reclamaciones;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Reclamaciones;

/// <summary>
/// «Gestionar» reclama los documentos de un Trabajador de Empresa a la Empresa que lo emplea, al contacto de reclamación de
/// su Delegación (decisión de Chris, 2026-10-18); sin Delegación o con una Delegación sin correo, a la agenda de la Empresa.
/// Ningún test envía correo: el registro y el envío son el doble <see cref="RegistroEnvioReclamacionServiceFalso"/>.
/// </summary>
public class ReclamacionEmpresaEmpleadoraTests
{
    private static readonly DateOnly Hoy = DiaDeNegocio.Hoy();
    private const string CorreoSevilla = "reclamaciones.sevilla@contratista.example";

    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly DocumentosQueryContextFalso _documentos = new();
    private readonly TrabajadoresQueryContextFalso _trabajadores = new();
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly AsignacionesQueryContextFalso _asignaciones = new();
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly DelegacionEmpresaYOficioEmpresaTests.CatalogoFalso _catalogo = new();
    private readonly ResolucionDestinatariosAgendaServiceFalso _agenda = new();
    private readonly RegistroEnvioReclamacionServiceFalso _registro = new();
    private readonly ReclamacionesQueryContextFalso _reclamaciones = new();
    private readonly ProyectosQueryContextFalso _proyectos = new();

    private readonly Empresa _cliente = Empresa.CrearComoCliente("Cliente SA", "B12345674", false, null, null);
    private readonly Empresa _contratista = new("Contratista SL", "B12345674");
    private readonly Centro _centro;
    private readonly TipoDocumento _tipo = new("Ficha de riesgos", null, false, 1, AmbitoAplicacion.Trabajador);
    private readonly DelegacionEmpresa _sevilla;
    private readonly DelegacionEmpresa _malagaSinCorreo;
    private readonly Trabajador _anaSevilla;
    private readonly Trabajador _beaSevilla;
    private readonly Trabajador _carlosSinDelegacion;
    private readonly Trabajador _davidMalaga;
    private readonly Trabajador _saraSubcontrata;

    private static readonly DestinatarioAgendaDto ContactoAgendaEmpresa =
        new(Guid.NewGuid(), "Agenda Contratista", "agenda@contratista.example", ["Ficha de riesgos"]);

    public ReclamacionEmpresaEmpleadoraTests()
    {
        _centro = new Centro(_cliente.Id, _contratista.Id, "Centro Norte");
        _sevilla = new DelegacionEmpresa(_contratista.Id, "Sevilla");
        _sevilla.FijarContactoReclamacion("Marta Sevilla", CorreoSevilla, null);
        _malagaSinCorreo = new DelegacionEmpresa(_contratista.Id, "Málaga");
        _malagaSinCorreo.FijarContactoReclamacion("Luis Málaga", null, "600000000");
        _catalogo.Agregar(_sevilla);
        _catalogo.Agregar(_malagaSinCorreo);
        _empresas.ListaDelegacionesEmpresa.AddRange([_sevilla, _malagaSinCorreo]);

        _anaSevilla = DeContratista("Ana", "00000000T", _sevilla);
        _beaSevilla = DeContratista("Bea", "00000001R", _sevilla);
        _carlosSinDelegacion = DeContratista("Carlos", "00000002W", null);
        _davidMalaga = DeContratista("David", "00000003A", _malagaSinCorreo);
        _saraSubcontrata = Trabajador.DeSubcontrata(Guid.NewGuid(), "Sara", "Ruiz", "12345678Z");
        _trabajadores.ListaTrabajadores.Add(_saraSubcontrata);

        _empresas.ListaEmpresas.Add(_cliente);
        _empresas.ListaEmpresas.Add(_contratista);
        _centros.ListaCentros.Add(_centro);
        _tipos.ListaTiposDocumento.Add(_tipo);
        _agenda.RespuestaResolverParaEmpresaAsync = [ContactoAgendaEmpresa];
    }

    private Trabajador DeContratista(string nombre, string dni, DelegacionEmpresa? delegacion)
    {
        var trabajador = Trabajador.DeEmpresa(_contratista.Id, nombre, "Pérez", dni);
        if (delegacion is not null)
            trabajador.FijarDelegacionEmpresaYOficio(delegacion, null);
        _trabajadores.ListaTrabajadores.Add(trabajador);
        _asignaciones.ListaAsignaciones.Add(new Asignacion(trabajador.Id, _centro.Id, new DateOnly(2026, 1, 1)));
        return trabajador;
    }

    private ReclamacionEmpresaEmpleadoraService Servicio(AlcanceDatosServiceFalso? alcance = null, string rol = "GestorCae") =>
        new(_trabajadores, _empresas, _catalogo, alcance ?? new AlcanceDatosServiceFalso(), PoliticaNotaInternaPruebas.Con(rol), _agenda, Destinos(), _proyectos);

    private DestinoDeReclamacionesEnviadasService Destinos() => new(_reclamaciones, _documentos, _trabajadores, _empresas, _asignaciones, _centros);

    private EnviarReclamacionEmpresaEmpleadoraCommandHandler Handler(AlcanceDatosServiceFalso? alcance = null, string rol = "GestorCae")
    {
        alcance ??= new AlcanceDatosServiceFalso();
        var pendientes = PendientesDeReclamacionPruebas.Crear(
            _documentos, _tipos, _trabajadores, _asignaciones, _centros, _empresas, alcance);
        return new(_empresas, _documentos, _trabajadores, _tipos, _asignaciones, _centros, alcance, Servicio(alcance, rol), _registro, pendientes);
    }

    private Documento DocumentoQueVence(Trabajador trabajador)
    {
        var documento = Documento.DeTrabajador(trabajador.Id, _tipo.Id, Hoy.AddYears(-1), VigenciaDocumento.VenceEl(Hoy.AddDays(10)));
        _documentos.ListaDocumentos.Add(documento);
        return documento;
    }

    private DocumentoReclamableDto Reclamable(Trabajador trabajador) =>
        new(Guid.NewGuid(), trabajador.Id, trabajador.Nombre, _tipo.Id, _tipo.Nombre, Hoy.AddDays(10), EstadoDocumento.Proximo);

    private LoteReclamacionClienteDto LoteDelCliente(params DocumentoReclamableDto[] documentos) =>
        new(_cliente.Id, _cliente.RazonSocial, null, documentos);

    [Fact]
    public async Task Dos_Trabajadores_de_la_misma_Delegacion_salen_en_un_unico_lote_a_su_contacto_de_reclamacion()
    {
        var reagrupados = await Servicio().ReagruparAsync([LoteDelCliente(Reclamable(_anaSevilla), Reclamable(_beaSevilla))], centroId: null, CancellationToken.None);

        reagrupados.LotesCliente.Should().BeEmpty("lo de un Trabajador de Empresa nunca se reclama al Cliente del Centro");
        var lote = reagrupados.LotesEmpresaEmpleadora.Should().ContainSingle().Subject;
        lote.TitularId.Should().Be(_contratista.Id);
        lote.Documentos.Should().HaveCount(2);
        lote.EmpresaEmpleadora.Should().Be(new DestinoEmpresaEmpleadoraDto(_sevilla.Id, "Sevilla"));
        var destinatario = lote.Destinatarios.Should().ContainSingle().Subject;
        destinatario.Email.Should().Be(CorreoSevilla);
        destinatario.Nombre.Should().Be("Marta Sevilla");
    }

    [Fact]
    public async Task Sin_Delegacion_o_con_una_Delegacion_sin_correo_va_a_la_agenda_de_la_Empresa_en_un_solo_lote()
    {
        var reagrupados = await Servicio().ReagruparAsync(
            [LoteDelCliente(Reclamable(_carlosSinDelegacion), Reclamable(_davidMalaga), Reclamable(_anaSevilla))], centroId: null, CancellationToken.None);

        reagrupados.LotesEmpresaEmpleadora.Should().HaveCount(2);
        var aLaAgenda = reagrupados.LotesEmpresaEmpleadora.Single(l => l.EmpresaEmpleadora!.DelegacionEmpresaId is null);
        aLaAgenda.Documentos.Select(d => d.TrabajadorId).Should().BeEquivalentTo([_carlosSinDelegacion.Id, _davidMalaga.Id]);
        aLaAgenda.Destinatarios.Should().Equal(ContactoAgendaEmpresa);
        _agenda.UltimaLlamadaResolverParaEmpresasAsync!.Keys.Should().Equal(_contratista.Id);
    }

    [Fact]
    public async Task Lo_de_un_Trabajador_de_Subcontrata_sigue_yendo_al_Cliente()
    {
        var deSubcontrata = Reclamable(_saraSubcontrata);

        var reagrupados = await Servicio().ReagruparAsync([LoteDelCliente(deSubcontrata, Reclamable(_anaSevilla))], centroId: null, CancellationToken.None);

        reagrupados.LotesCliente.Should().ContainSingle().Which.Documentos.Should().Equal(deSubcontrata);
        reagrupados.LotesEmpresaEmpleadora.Should().ContainSingle().Which.TitularId.Should().Be(_contratista.Id);
    }

    [Fact]
    public async Task Los_lotes_del_Cliente_que_ceden_lo_de_la_Empresa_se_dirigen_a_quien_recibe_lo_que_les_queda()
    {
        var otroTipo = new TipoDocumento("Formación PRL", null, false, 2, AmbitoAplicacion.Trabajador);
        DestinatarioAgendaDto deLaFicha = new(Guid.NewGuid(), "Dueño de la ficha", "ficha@cliente.example", [_tipo.Nombre]);
        DestinatarioAgendaDto deLaFormacion = new(Guid.NewGuid(), "Dueño de la formación", "formacion@cliente.example", [otroTipo.Nombre]);
        _agenda.RespuestaResolverAsync = [deLaFicha];
        var deSara = Reclamable(_saraSubcontrata);
        var faltaASara = new DocumentoPendienteDto(null, _saraSubcontrata.Id, "Sara Ruiz", otroTipo.Id, otroTipo.Nombre, MotivoPendienteDeReclamacion.Ausente);
        var mixto = LoteDelCliente(deSara, Reclamable(_anaSevilla) with { TipoDocumentoId = otroTipo.Id }) with
        {
            Destinatarios = [deLaFicha, deLaFormacion],
        };
        var otroMixto = mixto with { ClienteId = Guid.NewGuid(), PendientesSinFecha = [faltaASara] };
        var sinCeder = LoteDelCliente(deSara) with { ClienteId = Guid.NewGuid(), Destinatarios = [deLaFormacion] };

        var reagrupados = await Servicio().ReagruparAsync([mixto, otroMixto, sinCeder], centroId: null, CancellationToken.None);

        reagrupados.LotesCliente.Select(l => l.ClienteId).Should().Equal(mixto.ClienteId, otroMixto.ClienteId, sinCeder.ClienteId);
        reagrupados.LotesCliente[0].Destinatarios.Should().Equal(deLaFicha);
        reagrupados.LotesCliente[1].Destinatarios.Should().Equal(deLaFicha);
        reagrupados.LotesCliente[2].Destinatarios.Should().Equal(deLaFormacion);
        var llamada = _agenda.LlamadasResolverParaClientes.Should().ContainSingle("una sola resolución para todos los lotes").Subject;
        llamada.CentroId.Should().BeNull();
        llamada.TiposPorCliente.Keys.Should().BeEquivalentTo([mixto.ClienteId, otroMixto.ClienteId]);
        llamada.TiposPorCliente[mixto.ClienteId].Should().Equal(_tipo.Id);
        llamada.TiposPorCliente[otroMixto.ClienteId].Should().BeEquivalentTo([_tipo.Id, otroTipo.Id]);
    }

    [Fact]
    public async Task Una_Empresa_fuera_de_la_Asignacion_de_Cartera_no_se_ofrece_ni_a_ella_ni_al_Cliente()
    {
        var fueraDeCartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsParaGestion: []);

        var reagrupados = await Servicio(fueraDeCartera).ReagruparAsync([LoteDelCliente(Reclamable(_anaSevilla))], centroId: null, CancellationToken.None);

        reagrupados.LotesEmpresaEmpleadora.Should().BeEmpty();
        reagrupados.LotesCliente.Should().BeEmpty("caer de vuelta al Cliente reclamaría a quien la decisión excluye");
    }

    [Fact]
    public async Task Quien_no_lee_la_nota_interna_recibe_el_lote_de_la_Delegacion_sin_destinatario()
    {
        var reagrupados = await Servicio(rol: "Cliente").ReagruparAsync([LoteDelCliente(Reclamable(_anaSevilla))], centroId: null, CancellationToken.None);

        var lote = reagrupados.LotesEmpresaEmpleadora.Should().ContainSingle().Subject;
        lote.EmpresaEmpleadora!.DelegacionEmpresaId.Should().Be(_sevilla.Id);
        lote.Destinatarios.Should().BeEmpty("el contacto de la Delegación es un dato personal que solo ve quien lee la nota interna");
    }

    [Fact]
    public async Task Un_plazo_en_un_solo_Centro_da_una_unica_renovacion_a_la_Empresa_empleadora()
    {
        var otro = new Empresa("Empresa Oeste");
        var oeste = new Centro(otro.Id, _contratista.Id, "Planta Oeste");
        _empresas.ListaEmpresas.Add(otro);
        _centros.ListaCentros.Add(oeste);
        _asignaciones.ListaAsignaciones.Add(new Asignacion(_anaSevilla.Id, oeste.Id, Hoy));
        _tipos.ListaTiposDocumentoCentros.Add(new TipoDocumentoCentro(_tipo.Id, oeste.Id, periodicidadEspecialMeses: 4));
        var documento = Documento.DeTrabajador(_anaSevilla.Id, _tipo.Id, Hoy.AddYears(-1), VigenciaDocumento.SinConfirmar);
        _documentos.ListaDocumentos.Add(documento);

        var lotes = await LoteDeTrabajador().Handle(new(TrabajadorId: _anaSevilla.Id, IncluirPendientesSinFecha: true), default);
        lotes.Single(l => l.ClienteId == _cliente.Id).PendientesSinFecha.Should().ContainSingle(p => p.DocumentoId == documento.Id);
        lotes.Single(l => l.ClienteId == otro.Id).Documentos.Should().ContainSingle(d => d.DocumentoId == documento.Id);

        var lote = (await Servicio().ReagruparAsync(lotes, centroId: null, default)).LotesEmpresaEmpleadora.Should().ContainSingle().Which;
        var renovacion = lote.Documentos.Should().ContainSingle().Which;
        renovacion.DocumentoId.Should().Be(documento.Id);
        renovacion.Centro!.CentroId.Should().Be(oeste.Id);
        lote.PendientesSinFecha.Should().BeEmpty();
    }

    [Fact]
    public async Task La_Empresa_empleadora_recibe_una_renovacion_por_el_primer_plazo_y_el_Centro_que_lo_fija()
    {
        var otro = new Empresa("Empresa Oeste");
        var oeste = new Centro(otro.Id, _contratista.Id, "Planta Oeste");
        _empresas.ListaEmpresas.Add(otro);
        _centros.ListaCentros.Add(oeste);
        _asignaciones.ListaAsignaciones.Add(new Asignacion(_anaSevilla.Id, oeste.Id, Hoy));
        _tipos.ListaTiposDocumentoCentros.AddRange([
            new TipoDocumentoCentro(_tipo.Id, _centro.Id, periodicidadEspecialMeses: 8),
            new TipoDocumentoCentro(_tipo.Id, oeste.Id, periodicidadEspecialMeses: 4)
        ]);
        var documento = Documento.DeTrabajador(_anaSevilla.Id, _tipo.Id, Hoy.AddYears(-1), VigenciaDocumento.SinConfirmar);
        _documentos.ListaDocumentos.Add(documento);

        var lotes = await LoteDeTrabajador().Handle(new(TrabajadorId: _anaSevilla.Id, IncluirPendientesSinFecha: true), default);
        var porEmpresa = await Servicio().ReagruparAsync(lotes.OrderByDescending(l => l.Documentos.FirstOrDefault()?.FechaVencimiento).ToList(), centroId: null, default);
        var lote = porEmpresa.LotesEmpresaEmpleadora.Should().ContainSingle().Which;
        var plazo = documento.FechaEmision.AddMonths(4);
        lote.Documentos.Should().ContainSingle().Which.FechaVencimiento.Should().Be(plazo);
        lote.PendientesSinFecha.Should().BeEmpty();

        var envio = await Handler().PrepararAsync(new(_contratista.Id, _sevilla.Id, [documento.Id]), default);

        envio.EsExitoso.Should().BeTrue();
        envio.Valor.CuerpoHtml.Should().Contain(oeste.Nombre).And.Contain(plazo.ToString("dd/MM/yyyy")).And.NotContain(_centro.Nombre);

        var delNorte = await LoteDeTrabajador().Handle(new(CentroId: _centro.Id, TrabajadorId: _anaSevilla.Id), default);
        var acotado = (await Servicio().ReagruparAsync(delNorte, centroId: null, default)).LotesEmpresaEmpleadora.Single();
        acotado.CentrosParaPlazos.Should().Equal(_centro.Id);
        var desdeCentro = await Handler().PrepararAsync(new(_contratista.Id, _sevilla.Id, [documento.Id])
        {
            CentrosParaPlazos = acotado.CentrosParaPlazos
        }, default);
        desdeCentro.EsExitoso.Should().BeTrue();
        desdeCentro.Valor.CuerpoHtml.Should().Contain(_centro.Nombre).And.NotContain(oeste.Nombre)
            .And.Contain(acotado.Documentos.Single().FechaVencimiento.ToString("dd/MM/yyyy"));
    }

    [Theory]
    [InlineData(14, EstadoDocumento.SinConfirmar)]
    [InlineData(12, EstadoDocumento.Urgente)]
    [InlineData(6, EstadoDocumento.Vencido)]
    public async Task Un_documento_sin_fecha_propia_se_reclama_por_acceso_en_todo_el_plazo_del_Centro(int meses, EstadoDocumento estado)
    {
        _tipos.ListaTiposDocumentoCentros.Add(new TipoDocumentoCentro(_tipo.Id, _centro.Id, periodicidadEspecialMeses: meses));
        var emision = Hoy.AddYears(-1);
        var sinConfirmar = Documento.DeTrabajador(_anaSevilla.Id, _tipo.Id, emision, VigenciaDocumento.SinConfirmar);
        var confirmado = Documento.DeTrabajador(_beaSevilla.Id, _tipo.Id, emision, VigenciaDocumento.VenceEl(Hoy.AddYears(2)));
        _documentos.ListaDocumentos.AddRange([sinConfirmar, confirmado]);

        var documentos = (await LoteDeTrabajador().Handle(new(IncluirPendientesSinFecha: true), default)).Single().Documentos;

        var deAna = documentos.Single(d => d.DocumentoId == sinConfirmar.Id);
        deAna.Estado.Should().Be(estado);
        DocumentoReclamablePorAcceso.SeReclama(deAna).Should().BeTrue("ya no está entre los pendientes sin fecha");
        documentos.Single(d => d.DocumentoId == confirmado.Id).Estado.Should()
            .Be(estado == EstadoDocumento.SinConfirmar ? EstadoDocumento.Vigente : estado, "con fecha propia manda el plazo");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_Documento_corregido_mientras_se_prepara_el_envio_no_se_reclama_a_la_Empresa_empleadora(bool cambiaLaEmision)
    {
        _tipos.ListaTiposDocumentoCentros.Add(new TipoDocumentoCentro(_tipo.Id, _centro.Id, periodicidadEspecialMeses: 6));
        var documento = Documento.DeTrabajador(_anaSevilla.Id, _tipo.Id, Hoy.AddYears(-1), VigenciaDocumento.VenceEl(Hoy.AddYears(1)));
        _documentos.ListaDocumentos.Add(documento);
        var alcance = new AlcanceDatosServiceFalso();
        var pendientes = CorreccionTrasLeerLosPlazos.Crear(
            PendientesDeReclamacionPruebas.Crear(_documentos, _tipos, _trabajadores, _asignaciones, _centros, _empresas, alcance),
            () => documento.CorregirVigencia(cambiaLaEmision ? Hoy : documento.FechaEmision, cambiaLaEmision ? documento.Vigencia : VigenciaDocumento.NoCaduca));
        var handler = new EnviarReclamacionEmpresaEmpleadoraCommandHandler(
            _empresas, _documentos, _trabajadores, _tipos, _asignaciones, _centros, alcance, Servicio(alcance), _registro, pendientes);

        (await handler.Handle(new(_contratista.Id, _sevilla.Id, [documento.Id]), default)).Error.Codigo.Should().Be("Reclamacion.PlazosDesactualizados");
        _registro.VecesLlamado.Should().Be(0);
    }

    [Fact]
    public async Task El_lote_y_el_envio_a_la_Empresa_empleadora_toman_el_plazo_de_los_mismos_Centros()
    {
        // Una cartera del Tenant entero ve también Centros cuya Empresa titular no es un Cliente empresarial: no dan pie a reclamar.
        var titular = new Empresa("Empresa Oeste");
        var oeste = new Centro(titular.Id, _contratista.Id, "Planta Oeste");
        _empresas.ListaEmpresas.Add(titular);
        _centros.ListaCentros.Add(oeste);
        _asignaciones.ListaAsignaciones.Add(new Asignacion(_anaSevilla.Id, oeste.Id, Hoy));
        _tipos.ListaTiposDocumentoCentros.AddRange([
            new TipoDocumentoCentro(_tipo.Id, _centro.Id, periodicidadEspecialMeses: 8),
            new TipoDocumentoCentro(_tipo.Id, oeste.Id, periodicidadEspecialMeses: 4)
        ]);
        var documento = Documento.DeTrabajador(_anaSevilla.Id, _tipo.Id, Hoy.AddYears(-1), VigenciaDocumento.VenceEl(Hoy.AddYears(1)));
        _documentos.ListaDocumentos.Add(documento);
        var alcance = new AlcanceDatosServiceFalso(false, clienteIdsVisibles: [_cliente.Id], trabajadorIdsVisibles: [_anaSevilla.Id],
            empresaIdsVisibles: [_contratista.Id], centroIdsVisibles: [_centro.Id, oeste.Id], alcanzaElTenantEntero: true);

        var lotes = await LoteDeTrabajador(alcance).Handle(new(TrabajadorId: _anaSevilla.Id), default);
        var lote = (await Servicio(alcance).ReagruparAsync(lotes, centroId: null, default)).LotesEmpresaEmpleadora.Single();
        var plazos = lote.PlazosDe([documento.Id]);
        plazos.Should().Equal(new PlazoReclamado(documento.Id, documento.FechaEmision.AddMonths(8), _centro.Id));

        var envio = await Handler(alcance).PrepararAsync(
            new(_contratista.Id, _sevilla.Id, [documento.Id]) { CentrosParaPlazos = lote.CentrosParaPlazos, PlazosConfirmados = plazos }, default);

        envio.EsExitoso.Should().BeTrue("se envía exactamente lo que se enseñó");
        envio.Valor.CuerpoHtml.Should().Contain(_centro.Nombre).And.NotContain(oeste.Nombre);
    }

    [Fact]
    public async Task El_envio_a_la_Delegacion_registra_a_la_Empresa_con_documentos_de_Trabajador_y_va_al_contacto_de_reclamacion()
    {
        var documento = DocumentoQueVence(_anaSevilla);
        var comando = new EnviarReclamacionEmpresaEmpleadoraCommand(_contratista.Id, _sevilla.Id, [documento.Id], ContactoIdsSeleccionados: [_sevilla.Id]);

        var preparada = await Handler().PrepararAsync(comando, CancellationToken.None);
        var resultado = await Handler().Handle(comando, CancellationToken.None);

        preparada.EsExitoso.Should().BeTrue(preparada.EsFallido ? preparada.Error.Mensaje : null);
        preparada.Valor.EmpresaEmpleadora.Should().Be(new DestinoEmpresaEmpleadoraDto(_sevilla.Id, "Sevilla"));
        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : null);
        _registro.VecesLlamado.Should().Be(1);
        _registro.UltimoTitular.Should().Be(new TitularReclamacion(_contratista.Id, _contratista.RazonSocial, AmbitoAplicacion.Empresa, DocumentosDeTrabajadores: true));
        _registro.UltimosDestinatarios.Should().Equal(CorreoSevilla);
        _registro.UltimosDocumentoIds.Should().Equal(documento.Id);
    }

    [Fact]
    public async Task El_envio_a_una_Empresa_fuera_de_la_Asignacion_de_Cartera_se_rechaza_sin_enviar()
    {
        var documento = DocumentoQueVence(_anaSevilla);
        var fueraDeCartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsParaGestion: []);

        var resultado = await Handler(fueraDeCartera).Handle(
            new EnviarReclamacionEmpresaEmpleadoraCommand(_contratista.Id, _sevilla.Id, [documento.Id]), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Reclamacion.SinAcceso");
        _registro.VecesLlamado.Should().Be(0);
    }

    private Documento DocumentoDeEmpresaQueVence(Empresa empresa)
    {
        var tipoEmpresa = _tipos.ListaTiposDocumento.FirstOrDefault(t => t.AmbitoAplicacion == AmbitoAplicacion.Empresa)
            ?? new TipoDocumento("Certificado de la Seguridad Social", null, false, 1, AmbitoAplicacion.Empresa);
        if (!_tipos.ListaTiposDocumento.Contains(tipoEmpresa))
            _tipos.ListaTiposDocumento.Add(tipoEmpresa);
        var documento = Documento.DeEmpresa(empresa.Id, tipoEmpresa.Id, Hoy.AddYears(-1), VigenciaDocumento.VenceEl(Hoy.AddDays(5)));
        _documentos.ListaDocumentos.Add(documento);
        return documento;
    }

    [Fact]
    public async Task Por_acceso_lo_de_la_Empresa_y_lo_de_su_Trabajador_salen_en_un_solo_correo_a_la_Delegacion()
    {
        var deAna = DocumentoQueVence(_anaSevilla);
        var deLaEmpresa = DocumentoDeEmpresaQueVence(_contratista);

        var resultado = await Handler().Handle(
            new EnviarReclamacionEmpresaEmpleadoraCommand(_contratista.Id, _sevilla.Id, [deAna.Id, deLaEmpresa.Id]), CancellationToken.None);

        resultado.EsFallido.Should().BeFalse(resultado.EsFallido ? resultado.Error.Mensaje : null);
        _registro.VecesLlamado.Should().Be(1, "un solo borrador");
        _registro.UltimosDestinatarios.Should().Equal(CorreoSevilla);
        _registro.UltimosDocumentoIds.Should().BeEquivalentTo([deAna.Id, deLaEmpresa.Id]);
        _registro.UltimoCuerpoHtml.Should().Contain("Certificado de la Seguridad Social").And.Contain(EnviarReclamacionEmpresaEmpleadoraCommandHandler.RotuloEmpresa);
    }

    [Fact]
    public async Task Un_documento_de_otra_Empresa_no_viaja_en_la_reclamacion_por_acceso()
    {
        var deAna = DocumentoQueVence(_anaSevilla);
        var deOtraEmpresa = DocumentoDeEmpresaQueVence(_cliente);

        var resultado = await Handler().Handle(
            new EnviarReclamacionEmpresaEmpleadoraCommand(_contratista.Id, _sevilla.Id, [deAna.Id, deOtraEmpresa.Id]), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Reclamacion.DocumentosDesactualizados");
        _registro.VecesLlamado.Should().Be(0);
    }

    [Fact]
    public async Task Lo_de_la_Empresa_fuera_de_la_Asignacion_de_Cartera_se_rechaza_sin_enviar()
    {
        var deLaEmpresa = DocumentoDeEmpresaQueVence(_contratista);
        var fueraDeCartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsParaGestion: []);

        var resultado = await Handler(fueraDeCartera).Handle(
            new EnviarReclamacionEmpresaEmpleadoraCommand(_contratista.Id, null, [deLaEmpresa.Id]), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Reclamacion.SinAcceso");
        _registro.VecesLlamado.Should().Be(0);
    }

    [Fact]
    public async Task Solo_lo_de_la_Empresa_sin_ningun_Trabajador_no_se_envia_por_este_comando()
    {
        var deLaEmpresa = DocumentoDeEmpresaQueVence(_contratista);

        var resultado = await Handler().Handle(
            new EnviarReclamacionEmpresaEmpleadoraCommand(_contratista.Id, null, [deLaEmpresa.Id]), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue("lo de la Empresa sola va por EnviarReclamacionEmpresaCommand");
        resultado.Error.Codigo.Should().Be("Reclamacion.DocumentosDesactualizados");
        _registro.VecesLlamado.Should().Be(0);
    }

    /// <summary>
    /// Seguimiento de la PR #1528: la reclamación preventiva o por acceso pide también el documento de la Empresa que el Centro
    /// exige sin marcarlo «bloquea el acceso» y que falta. Antes el envío lo rechazaba por desactualizado: la regla solo conocía
    /// los ausentes de Empresa que bloquean.
    /// </summary>
    [Fact]
    public async Task Por_acceso_el_documento_de_la_Empresa_que_el_Centro_exige_sin_bloquear_y_falta_sale_junto_a_lo_del_Trabajador()
    {
        var deAna = DocumentoQueVence(_anaSevilla);
        var plan = new TipoDocumento("Plan de prevención", null, false, 2, AmbitoAplicacion.Empresa);
        _tipos.ListaTiposDocumento.Add(plan);
        _tipos.ListaTiposDocumentoCentros.Add(new TipoDocumentoCentro(plan.Id, _centro.Id, incluido: true, bloqueaAcceso: false));

        var resultado = await Handler().Handle(
            new EnviarReclamacionEmpresaEmpleadoraCommand(_contratista.Id, _sevilla.Id, [deAna.Id], Pendientes: [PendienteSinFecha.Ausente(null, plan.Id)]),
            CancellationToken.None);

        resultado.EsFallido.Should().BeFalse(resultado.EsFallido ? resultado.Error.Mensaje : null);
        _registro.VecesLlamado.Should().Be(1, "un solo borrador");
        _registro.UltimosDestinatarios.Should().Equal(CorreoSevilla);
        _registro.UltimoCuerpoHtml.Should().Contain(System.Net.WebUtility.HtmlEncode(plan.Nombre))
            .And.Contain(EnviarReclamacionEmpresaEmpleadoraCommandHandler.RotuloEmpresa);
    }

    // ---- Lo pendiente sin fecha: de la Empresa, del Trabajador y lo que no es de este envío ----

    private Documento DocumentoSinConfirmarDeEmpresa(Empresa empresa)
    {
        var tipoEmpresa = _tipos.ListaTiposDocumento.FirstOrDefault(t => t.AmbitoAplicacion == AmbitoAplicacion.Empresa)
            ?? new TipoDocumento("Certificado de la Seguridad Social", null, false, 1, AmbitoAplicacion.Empresa);
        if (!_tipos.ListaTiposDocumento.Contains(tipoEmpresa))
            _tipos.ListaTiposDocumento.Add(tipoEmpresa);
        var documento = Documento.DeEmpresa(empresa.Id, tipoEmpresa.Id, Hoy.AddYears(-1), VigenciaDocumento.SinConfirmar);
        _documentos.ListaDocumentos.Add(documento);
        return documento;
    }

    private Documento DocumentoSinConfirmarDeTrabajador(Trabajador trabajador)
    {
        var documento = Documento.DeTrabajador(trabajador.Id, _tipo.Id, Hoy.AddYears(-1), VigenciaDocumento.SinConfirmar);
        _documentos.ListaDocumentos.Add(documento);
        return documento;
    }

    [Fact]
    public async Task Un_sin_confirmar_de_un_documento_de_la_Empresa_sale_junto_a_lo_del_Trabajador()
    {
        var deAna = DocumentoQueVence(_anaSevilla);
        var sinConfirmarEmpresa = DocumentoSinConfirmarDeEmpresa(_contratista);

        var resultado = await Handler().Handle(
            new EnviarReclamacionEmpresaEmpleadoraCommand(
                _contratista.Id, _sevilla.Id, [deAna.Id], Pendientes: [PendienteSinFecha.SinConfirmar(sinConfirmarEmpresa.Id)]),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : null);
        _registro.VecesLlamado.Should().Be(1);
        _registro.UltimosDocumentoIds.Should().BeEquivalentTo([deAna.Id, sinConfirmarEmpresa.Id]);
        _registro.UltimoCuerpoHtml.Should().Contain($">{EnviarReclamacionEmpresaEmpleadoraCommandHandler.RotuloEmpresa}<", "lo de la Empresa va con el rótulo de la Empresa");
    }

    [Fact]
    public async Task Un_sin_confirmar_de_un_documento_de_un_Trabajador_de_la_Delegacion_sale_como_del_Trabajador()
    {
        var sinConfirmarDeAna = DocumentoSinConfirmarDeTrabajador(_anaSevilla);

        var resultado = await Handler().Handle(
            new EnviarReclamacionEmpresaEmpleadoraCommand(
                _contratista.Id, _sevilla.Id, [], Pendientes: [PendienteSinFecha.SinConfirmar(sinConfirmarDeAna.Id)]),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : null);
        _registro.UltimosDocumentoIds.Should().BeEquivalentTo([sinConfirmarDeAna.Id]);
        _registro.UltimoCuerpoHtml.Should().Contain("Ana P&#233;rez", "va con el nombre del Trabajador (el HTML escapa la tilde), no con el rótulo de la Empresa");
        _registro.UltimoCuerpoHtml.Should().NotContain($">{EnviarReclamacionEmpresaEmpleadoraCommandHandler.RotuloEmpresa}<");
    }

    [Fact]
    public async Task Un_sin_confirmar_de_un_documento_de_otra_Empresa_falla_sin_enviar()
    {
        var deAna = DocumentoQueVence(_anaSevilla);
        var sinConfirmarAjeno = DocumentoSinConfirmarDeEmpresa(_cliente);

        var resultado = await Handler().Handle(
            new EnviarReclamacionEmpresaEmpleadoraCommand(
                _contratista.Id, _sevilla.Id, [deAna.Id], Pendientes: [PendienteSinFecha.SinConfirmar(sinConfirmarAjeno.Id)]),
            CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(PendientesDeReclamacionService.ErrorDesactualizados().Codigo);
        _registro.VecesLlamado.Should().Be(0);
    }

    [Fact]
    public async Task Un_ausente_con_el_Trabajador_de_otra_Empresa_falla_sin_enviar()
    {
        var requerido = new TipoDocumento("Formación PRL", null, false, 2, AmbitoAplicacion.Trabajador, RequisitoDocumental.Si);
        _tipos.ListaTiposDocumento.Add(requerido);
        var deAna = DocumentoQueVence(_anaSevilla);

        var resultado = await Handler().Handle(
            new EnviarReclamacionEmpresaEmpleadoraCommand(
                _contratista.Id, _sevilla.Id, [deAna.Id], Pendientes: [PendienteSinFecha.Ausente(_saraSubcontrata.Id, requerido.Id)]),
            CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(PendientesDeReclamacionService.ErrorDesactualizados().Codigo);
        _registro.VecesLlamado.Should().Be(0);
    }

    [Fact]
    public async Task Un_pedido_con_forma_mixta_falla_sin_enviar()
    {
        var deAna = DocumentoQueVence(_anaSevilla);
        var sinConfirmarDeAna = DocumentoSinConfirmarDeTrabajador(_anaSevilla);

        // «Sin confirmar» (con Documento) que además trae Trabajador y Tipo: ninguna de las dos formas válidas.
        var resultado = await Handler().Handle(
            new EnviarReclamacionEmpresaEmpleadoraCommand(
                _contratista.Id, _sevilla.Id, [deAna.Id],
                Pendientes: [new PendienteSinFecha(sinConfirmarDeAna.Id, _anaSevilla.Id, _tipo.Id)]),
            CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(PendientesDeReclamacionService.ErrorDesactualizados().Codigo);
        _registro.VecesLlamado.Should().Be(0);
    }

    [Fact]
    public async Task Sin_leer_la_nota_interna_el_envio_a_la_Delegacion_se_rechaza_sin_enviar()
    {
        var documento = DocumentoQueVence(_anaSevilla);

        var resultado = await Handler(rol: "Cliente").Handle(
            new EnviarReclamacionEmpresaEmpleadoraCommand(_contratista.Id, _sevilla.Id, [documento.Id]), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Reclamacion.SinAcceso");
        _registro.VecesLlamado.Should().Be(0);
    }

    [Fact]
    public async Task Una_Delegacion_que_perdio_el_correo_hace_fallar_el_envio_entero()
    {
        var documento = DocumentoQueVence(_anaSevilla);
        _sevilla.FijarContactoReclamacion("Marta Sevilla", null, null);

        var resultado = await Handler().Handle(
            new EnviarReclamacionEmpresaEmpleadoraCommand(_contratista.Id, _sevilla.Id, [documento.Id]), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Reclamacion.DelegacionEmpresaDesactualizada");
        _registro.VecesLlamado.Should().Be(0);
    }

    [Fact]
    public async Task Un_documento_de_un_Trabajador_de_otro_destino_no_viaja_en_el_lote_de_la_Delegacion()
    {
        var deSevilla = DocumentoQueVence(_anaSevilla);
        var sinDelegacion = DocumentoQueVence(_carlosSinDelegacion);

        var resultado = await Handler().Handle(
            new EnviarReclamacionEmpresaEmpleadoraCommand(_contratista.Id, _sevilla.Id, [deSevilla.Id, sinDelegacion.Id]), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("Reclamacion.DocumentosDesactualizados");
        _registro.VecesLlamado.Should().Be(0);
    }

    [Fact]
    public async Task El_envio_sin_Delegacion_va_a_la_agenda_de_la_Empresa()
    {
        var documento = DocumentoQueVence(_carlosSinDelegacion);

        var resultado = await Handler().Handle(
            new EnviarReclamacionEmpresaEmpleadoraCommand(_contratista.Id, null, [documento.Id]), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : null);
        _registro.UltimosDestinatarios.Should().Equal(ContactoAgendaEmpresa.Email);
        _agenda.UltimaLlamadaResolverParaEmpresaAsync!.Value.EmpresaId.Should().Be(_contratista.Id);
    }

    // ---- Alcance visible del envío: cada filtro, por separado ----

    private AlcanceDatosServiceFalso AlcanceSin(string fuera) => new(
        tieneAccesoTotal: false,
        clienteIdsVisibles: fuera == "Cliente" ? [] : [_cliente.Id],
        trabajadorIdsVisibles: fuera == "Trabajador" ? [] : [_anaSevilla.Id],
        centroIdsVisibles: fuera == "Centro" ? [] : [_centro.Id],
        empresaIdsParaGestion: [_contratista.Id]);

    [Fact]
    public async Task Con_todo_el_alcance_visible_el_envio_sale()
    {
        // El control de los tres casos de abajo: con la Empresa en cartera y todo lo demás visible, el mismo envío sí sale.
        var documento = DocumentoQueVence(_anaSevilla);

        var resultado = await Handler(AlcanceSin("nada")).Handle(
            new EnviarReclamacionEmpresaEmpleadoraCommand(_contratista.Id, _sevilla.Id, [documento.Id]), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : null);
    }

    [Theory]
    [InlineData("Trabajador")]
    [InlineData("Centro")]
    [InlineData("Cliente")]
    public async Task Un_documento_fuera_del_alcance_visible_no_viaja_aunque_la_Empresa_este_en_cartera(string fuera)
    {
        var documento = DocumentoQueVence(_anaSevilla);

        var resultado = await Handler(AlcanceSin(fuera)).Handle(
            new EnviarReclamacionEmpresaEmpleadoraCommand(_contratista.Id, _sevilla.Id, [documento.Id]), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue($"el {fuera} no es visible y el lote tampoco lo ofrecería");
        resultado.Error.Codigo.Should().Be("Reclamacion.DocumentosDesactualizados");
        _registro.VecesLlamado.Should().Be(0);
    }

    // ---- Voluntarios y ámbito del Tipo: la regla del Mes y la Semana ----

    private Trabajador VoluntarioDeSevilla(bool activo)
    {
        var voluntario = DeContratista("Vera", "00000005M", _sevilla);
        voluntario.CambiarTipoContratacion(TipoContratacion.Voluntario);
        if (activo)
        {
            // Un voluntario está activo mientras participa en un Evento sin terminar (ActividadVoluntarios).
            var evento = Proyecto.Crear(_cliente.Id, _centro.Id, "Evento Demo", Hoy.AddDays(-1), Hoy.AddDays(30), null, TipoProyecto.Evento);
            _proyectos.ListaProyectos.Add(evento);
            _proyectos.ListaProyectosTecnicos.Add(new ProyectoTecnico(evento.Id, voluntario.Id, Hoy.AddDays(-1)));
        }
        return voluntario;
    }

    [Fact]
    public async Task El_documento_de_un_voluntario_inactivo_hace_fallar_el_envio_entero()
    {
        var deAna = DocumentoQueVence(_anaSevilla);
        var delVoluntario = DocumentoQueVence(VoluntarioDeSevilla(activo: false));

        var resultado = await Handler().Handle(
            new EnviarReclamacionEmpresaEmpleadoraCommand(_contratista.Id, _sevilla.Id, [deAna.Id, delVoluntario.Id]), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue("el Mes y la Semana no lo ofrecen y el lote tampoco: todo o nada");
        resultado.Error.Codigo.Should().Be("Reclamacion.DocumentosDesactualizados");
        _registro.VecesLlamado.Should().Be(0);
    }

    [Fact]
    public async Task El_documento_de_un_voluntario_activo_sale_en_el_envio()
    {
        var delVoluntario = DocumentoQueVence(VoluntarioDeSevilla(activo: true));

        var resultado = await Handler().Handle(
            new EnviarReclamacionEmpresaEmpleadoraCommand(_contratista.Id, _sevilla.Id, [delVoluntario.Id]), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : null);
        _registro.UltimosDocumentoIds.Should().Equal(delVoluntario.Id);
    }

    [Fact]
    public async Task El_lote_no_ofrece_lo_de_un_voluntario_inactivo_ni_a_la_Empresa_ni_al_Cliente_y_si_lo_de_uno_activo()
    {
        var inactivo = VoluntarioDeSevilla(activo: false);
        var activo = Trabajador.DeEmpresa(_contratista.Id, "Alba", "Pérez", "00000006Y");
        activo.FijarDelegacionEmpresaYOficio(_sevilla, null);
        activo.CambiarTipoContratacion(TipoContratacion.Voluntario);
        _trabajadores.ListaTrabajadores.Add(activo);
        var evento = Proyecto.Crear(_cliente.Id, _centro.Id, "Evento Demo", Hoy.AddDays(-1), Hoy.AddDays(30), null, TipoProyecto.Evento);
        _proyectos.ListaProyectos.Add(evento);
        _proyectos.ListaProyectosTecnicos.Add(new ProyectoTecnico(evento.Id, activo.Id, Hoy.AddDays(-1)));

        var reagrupados = await Servicio().ReagruparAsync(
            [LoteDelCliente(Reclamable(inactivo), Reclamable(activo))], centroId: null, CancellationToken.None);

        reagrupados.LotesCliente.Should().BeEmpty("caer de vuelta al Cliente reclamaría lo que la regla excluye");
        reagrupados.LotesEmpresaEmpleadora.Should().ContainSingle()
            .Which.Documentos.Select(d => d.TrabajadorId).Should().Equal(activo.Id);
    }

    [Fact]
    public async Task Un_documento_de_Trabajador_de_un_Tipo_de_ambito_Empresa_hace_fallar_el_envio_entero()
    {
        var deAna = DocumentoQueVence(_anaSevilla);
        var tipoEmpresa = new TipoDocumento("Certificado de la Seguridad Social", null, false, 1, AmbitoAplicacion.Empresa);
        _tipos.ListaTiposDocumento.Add(tipoEmpresa);
        var deAmbitoEmpresa = Documento.DeTrabajador(_anaSevilla.Id, tipoEmpresa.Id, Hoy.AddYears(-1), VigenciaDocumento.VenceEl(Hoy.AddDays(10)));
        _documentos.ListaDocumentos.Add(deAmbitoEmpresa);

        var resultado = await Handler().Handle(
            new EnviarReclamacionEmpresaEmpleadoraCommand(_contratista.Id, _sevilla.Id, [deAna.Id, deAmbitoEmpresa.Id]), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue("el Mes y la Semana solo ofrecen Tipos de ámbito Trabajador desde la fila de un Trabajador");
        resultado.Error.Codigo.Should().Be("Reclamacion.DocumentosDesactualizados");
        _registro.VecesLlamado.Should().Be(0);
    }

    /// <summary>El lote de Trabajador REAL (ObtenerLoteReclamacionQueryHandler) sobre los mismos dobles que el envío.</summary>
    private ObtenerLoteReclamacionQueryHandler LoteDeTrabajador(AlcanceDatosServiceFalso? alcance = null)
    {
        alcance ??= new AlcanceDatosServiceFalso();
        var configuracion = new ConfiguracionQueryContextFalso();
        configuracion.ListaParametrosSistema.Add(new ParametroSistema(30, 7));
        return new(configuracion, _documentos, _tipos, _trabajadores, _asignaciones, _centros, _empresas, _reclamaciones, alcance, _agenda,
            PendientesDeReclamacionPruebas.Crear(_documentos, _tipos, _trabajadores, _asignaciones, _centros, _empresas, alcance));
    }

    /// <summary>Un Documento que cuelga de un Trabajador con un Tipo de ámbito Empresa: la aplicación no lo crea, la base podría tenerlo.</summary>
    private Documento DeTrabajadorConTipoDeAmbitoEmpresa(Trabajador trabajador, VigenciaDocumento vigencia)
    {
        var tipoEmpresa = new TipoDocumento("Certificado de la Seguridad Social", null, false, 1, AmbitoAplicacion.Empresa);
        _tipos.ListaTiposDocumento.Add(tipoEmpresa);
        var documento = Documento.DeTrabajador(trabajador.Id, tipoEmpresa.Id, Hoy.AddYears(-1), vigencia);
        _documentos.ListaDocumentos.Add(documento);
        return documento;
    }

    [Fact]
    public async Task Un_sin_confirmar_de_Trabajador_de_un_Tipo_de_ambito_Empresa_hace_fallar_el_envio_entero()
    {
        var deAna = DocumentoQueVence(_anaSevilla);
        var deAmbitoEmpresa = DeTrabajadorConTipoDeAmbitoEmpresa(_anaSevilla, VigenciaDocumento.SinConfirmar);

        var resultado = await Handler().Handle(
            new EnviarReclamacionEmpresaEmpleadoraCommand(
                _contratista.Id, _sevilla.Id, [deAna.Id], Pendientes: [PendienteSinFecha.SinConfirmar(deAmbitoEmpresa.Id)]),
            CancellationToken.None);

        resultado.EsFallido.Should().BeTrue("la vía «Sin confirmar» aplica la misma regla de ámbito que la vía con fecha: todo o nada");
        resultado.Error.Codigo.Should().Be(PendientesDeReclamacionService.ErrorDesactualizados().Codigo);
        _registro.VecesLlamado.Should().Be(0);
    }

    [Fact]
    public async Task Lo_que_el_lote_ofrece_a_la_Delegacion_lo_acepta_el_envio_y_un_Tipo_de_ambito_Empresa_no_se_ofrece()
    {
        var deAna = DocumentoQueVence(_anaSevilla);
        var sinConfirmarDeAna = DocumentoSinConfirmarDeTrabajador(_anaSevilla);
        var venceDeAmbitoEmpresa = DeTrabajadorConTipoDeAmbitoEmpresa(_anaSevilla, VigenciaDocumento.VenceEl(Hoy.AddDays(10)));
        var sinConfirmarDeAmbitoEmpresa = DeTrabajadorConTipoDeAmbitoEmpresa(_anaSevilla, VigenciaDocumento.SinConfirmar);

        var lotesCliente = await LoteDeTrabajador().Handle(new ObtenerLoteReclamacionQuery(IncluirPendientesSinFecha: true), CancellationToken.None);
        var sevilla = (await Servicio().ReagruparAsync(lotesCliente, centroId: null, CancellationToken.None))
            .LotesEmpresaEmpleadora.Single(l => l.EmpresaEmpleadora!.DelegacionEmpresaId == _sevilla.Id);
        var pendientesOfrecidos = sevilla.PendientesSinFecha ?? [];

        sevilla.Documentos.Select(d => d.DocumentoId).Should().Equal([deAna.Id], "un Tipo de ámbito Empresa no es de la vía del Trabajador");
        sevilla.Documentos.Select(d => d.DocumentoId).Should().NotContain(venceDeAmbitoEmpresa.Id);
        pendientesOfrecidos.Select(p => p.DocumentoId).Should().Contain(sinConfirmarDeAna.Id)
            .And.NotContain(sinConfirmarDeAmbitoEmpresa.Id);

        // Coherencia lote ↔ envío: enviar exactamente lo ofrecido sale entero.
        var resultado = await Handler().Handle(
            new EnviarReclamacionEmpresaEmpleadoraCommand(
                _contratista.Id, _sevilla.Id, [.. sevilla.Documentos.Select(d => d.DocumentoId)],
                Pendientes: [.. pendientesOfrecidos.Select(p => p.ComoPedido())]),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : null);
        _registro.UltimosDocumentoIds.Should().BeEquivalentTo([deAna.Id, sinConfirmarDeAna.Id]);
    }

    // ---- Lo que se pide sin fecha ----

    [Fact]
    public async Task Lo_que_le_falta_a_un_Trabajador_de_la_Delegacion_se_pide_en_el_mismo_envio_y_lo_de_otro_destino_no()
    {
        var requerido = new TipoDocumento("Formación PRL", null, false, 2, AmbitoAplicacion.Trabajador, RequisitoDocumental.Si);
        _tipos.ListaTiposDocumento.Add(requerido);

        var resultado = await Handler().Handle(
            new EnviarReclamacionEmpresaEmpleadoraCommand(_contratista.Id, _sevilla.Id, [], Pendientes: [PendienteSinFecha.Ausente(_anaSevilla.Id, requerido.Id)]),
            CancellationToken.None);
        var deOtroDestino = await Handler().Handle(
            new EnviarReclamacionEmpresaEmpleadoraCommand(_contratista.Id, _sevilla.Id, [], Pendientes: [PendienteSinFecha.Ausente(_carlosSinDelegacion.Id, requerido.Id)]),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : null);
        _registro.UltimosDocumentosQueFaltan.Should().Equal(new DocumentoQueFaltaPedido(requerido.Id, _anaSevilla.Id));
        deOtroDestino.EsFallido.Should().BeTrue("Carlos no es de la Delegación de Sevilla: su falta va en el lote de la agenda");
        deOtroDestino.Error.Codigo.Should().Be(PendientesDeReclamacionService.ErrorDesactualizados().Codigo);
        _registro.VecesLlamado.Should().Be(1);
    }

    [Fact]
    public async Task Lo_pendiente_sin_fecha_de_cada_Trabajador_va_en_el_lote_de_su_destino()
    {
        var faltaAna = new DocumentoPendienteDto(null, _anaSevilla.Id, "Ana Pérez", _tipo.Id, _tipo.Nombre, MotivoPendienteDeReclamacion.Ausente);
        var faltaCarlos = new DocumentoPendienteDto(null, _carlosSinDelegacion.Id, "Carlos Pérez", _tipo.Id, _tipo.Nombre, MotivoPendienteDeReclamacion.Ausente);

        var reagrupados = await Servicio().ReagruparAsync(
            [LoteDelCliente() with { PendientesSinFecha = [faltaAna, faltaCarlos] }], centroId: null, CancellationToken.None);

        reagrupados.LotesCliente.Should().BeEmpty();
        var sevilla = reagrupados.LotesEmpresaEmpleadora.Single(l => l.EmpresaEmpleadora!.DelegacionEmpresaId == _sevilla.Id);
        sevilla.Documentos.Should().BeEmpty();
        sevilla.PendientesSinFecha.Should().Equal(faltaAna);
        reagrupados.LotesEmpresaEmpleadora.Single(l => l.EmpresaEmpleadora!.DelegacionEmpresaId is null)
            .PendientesSinFecha.Should().Equal(faltaCarlos);
    }

    // ---- Última reclamación y «Reclamar de nuevo» ----

    [Fact]
    public async Task Cada_lote_trae_la_ultima_reclamacion_de_su_mismo_destino_y_no_la_de_documentos_de_empresa()
    {
        var haceTresDias = DateTime.UtcNow.AddDays(-3);
        var documentoAna = DocumentoQueVence(_anaSevilla);
        _reclamaciones.Lista.Add(ReclamacionDocumental.ParaEmpresaEmpleadora(
            _contratista.Id, Guid.NewGuid(), CorreoSevilla, haceTresDias, [documentoAna.Id]));
        _reclamaciones.Lista.Add(ReclamacionDocumental.ParaEmpresa(
            _contratista.Id, Guid.NewGuid(), "agenda@contratista.example", DateTime.UtcNow.AddDays(-1), [Guid.NewGuid()]));

        var reagrupados = await Servicio().ReagruparAsync(
            [LoteDelCliente(Reclamable(_anaSevilla), Reclamable(_carlosSinDelegacion))], centroId: null, CancellationToken.None);

        reagrupados.LotesEmpresaEmpleadora.Single(l => l.EmpresaEmpleadora!.DelegacionEmpresaId == _sevilla.Id)
            .UltimaReclamacionFechaUtc.Should().Be(haceTresDias);
        reagrupados.LotesEmpresaEmpleadora.Single(l => l.EmpresaEmpleadora!.DelegacionEmpresaId is null)
            .UltimaReclamacionFechaUtc.Should().BeNull("a la agenda no se le reclamó nada de sus Trabajadores; lo de la propia Empresa es otro asunto");
    }

    [Fact]
    public async Task Reclamar_de_nuevo_prepara_con_el_comando_de_la_Empresa_empleadora_y_su_Delegacion()
    {
        var documento = DocumentoQueVence(_anaSevilla);
        var enviada = ReclamacionDocumental.ParaEmpresaEmpleadora(
            _contratista.Id, Guid.NewGuid(), CorreoSevilla, DateTime.UtcNow.AddDays(-1), [documento.Id]);
        _reclamaciones.Lista.Add(enviada);

        var destino = (await Destinos().DerivarAsync([enviada.Id], CancellationToken.None))[enviada.Id];
        var previa = await new PrepararVistaPreviaReclamacionCommandHandler(null!, null!, Handler()).Handle(
            new PrepararVistaPreviaReclamacionCommand(AmbitoAplicacion.Empresa, _contratista.Id, [documento.Id], EmpresaEmpleadora: destino),
            CancellationToken.None);

        destino.Should().Be(new DestinoDeReclamacionEnviadaDto(_sevilla.Id, true));
        previa.EsExitoso.Should().BeTrue(previa.EsFallido ? previa.Error.Mensaje : null);
        previa.Valor.EmpresaEmpleadora.Should().Be(new DestinoEmpresaEmpleadoraDto(_sevilla.Id, "Sevilla"));
        previa.Valor.Correos.Should().Equal(CorreoSevilla);
        _registro.VecesLlamado.Should().Be(0, "la vista previa no envía");
    }

    [Fact]
    public async Task Una_reclamacion_cuyos_Trabajadores_ya_no_comparten_destino_no_se_reenvia()
    {
        var documentoAna = DocumentoQueVence(_anaSevilla);
        var mezclada = ReclamacionDocumental.ParaEmpresaEmpleadora(
            _contratista.Id, Guid.NewGuid(), CorreoSevilla, DateTime.UtcNow.AddDays(-1), [documentoAna.Id],
            documentosQueFaltan: [new DocumentoQueFaltaPedido(_tipo.Id, _carlosSinDelegacion.Id)]);
        var deEmpresa = ReclamacionDocumental.ParaEmpresa(
            _contratista.Id, Guid.NewGuid(), "agenda@contratista.example", DateTime.UtcNow.AddDays(-1), [Guid.NewGuid()]);
        _reclamaciones.Lista.AddRange([mezclada, deEmpresa]);

        var destinos = await Destinos().DerivarAsync([mezclada.Id, deEmpresa.Id], CancellationToken.None);
        var previa = await new PrepararVistaPreviaReclamacionCommandHandler(null!, null!, Handler()).Handle(
            new PrepararVistaPreviaReclamacionCommand(AmbitoAplicacion.Empresa, _contratista.Id, [documentoAna.Id], EmpresaEmpleadora: destinos[mezclada.Id]),
            CancellationToken.None);

        destinos.Should().ContainSingle("la de documentos de la propia Empresa no es de la Empresa empleadora");
        destinos[mezclada.Id].Should().Be(new DestinoDeReclamacionEnviadaDto(null, false));
        previa.EsFallido.Should().BeTrue();
        previa.Error.Codigo.Should().Be("Reclamacion.DelegacionEmpresaDesactualizada");
    }

    // ---- El dispatcher del cajón ----

    [Fact]
    public async Task El_dispatcher_con_PorEmpresaEmpleadora_reclama_a_la_Delegacion_y_deja_al_Cliente_lo_de_Subcontrata()
    {
        var deSubcontrata = Reclamable(_saraSubcontrata);
        var mediator = new MediatorFalso
        {
            Respuesta = (IReadOnlyList<LoteReclamacionClienteDto>)[LoteDelCliente(Reclamable(_anaSevilla), deSubcontrata)]
        };
        var handler = new ObtenerLoteReclamacionPorFiltroQueryHandler(mediator, Servicio());
        var filtro = new FiltroLoteDocumental(AmbitoAplicacion.Trabajador, [], _anaSevilla.Id);

        var conDelegacion = await handler.Handle(new ObtenerLoteReclamacionPorFiltroQuery(filtro, PorEmpresaEmpleadora: true), CancellationToken.None);
        var sinBandera = await handler.Handle(new ObtenerLoteReclamacionPorFiltroQuery(filtro), CancellationToken.None);

        conDelegacion.Should().HaveCount(2);
        conDelegacion[0].TitularId.Should().Be(_contratista.Id);
        conDelegacion[0].EmpresaEmpleadora.Should().Be(new DestinoEmpresaEmpleadoraDto(_sevilla.Id, "Sevilla"));
        conDelegacion[1].TitularId.Should().Be(_cliente.Id);
        conDelegacion[1].Documentos.Should().Equal(deSubcontrata);
        sinBandera.Should().ContainSingle("sin la bandera todo sigue yendo al Cliente, como antes")
            .Which.TitularId.Should().Be(_cliente.Id);
    }

    [Fact]
    public async Task Desde_un_Centro_lo_que_le_queda_al_Cliente_empresarial_se_ofrece_a_los_contactos_que_acepta_el_envio()
    {
        // Agenda real: el predeterminado del Centro va antes que el del Cliente empresarial.
        var contactos = new ContactosAgendaQueryContextFalso();
        var delCliente = ContactoAgenda.DeCliente(_cliente.Id, "General", "general@cliente.example", esPredeterminado: true);
        var delCentro = ContactoAgenda.DeCentro(_centro.Id, "Del Centro", "centro@cliente.example", esPredeterminado: true);
        contactos.ListaContactosAgenda.AddRange([delCliente, delCentro]);
        var agenda = new ResolucionDestinatariosAgendaService(contactos, _tipos);
        var servicio = new ReclamacionEmpresaEmpleadoraService(_trabajadores, _empresas, _catalogo, new AlcanceDatosServiceFalso(),
            PoliticaNotaInternaPruebas.Con("GestorCae"), agenda, Destinos(), _proyectos);
        var mediator = new MediatorFalso
        {
            Respuesta = (IReadOnlyList<LoteReclamacionClienteDto>)[LoteDelCliente(Reclamable(_anaSevilla), Reclamable(_saraSubcontrata))]
        };
        var handler = new ObtenerLoteReclamacionPorFiltroQueryHandler(mediator, servicio);
        var consulta = new ObtenerLoteReclamacionPorFiltroQuery(new FiltroLoteDocumental(AmbitoAplicacion.Trabajador, [], null), PorEmpresaEmpleadora: true);

        async Task<IEnumerable<Guid>> Ofrecidos(Guid? centroId) =>
            (await handler.Handle(consulta with { CentroId = centroId }, CancellationToken.None))
                .Single(l => l.EmpresaEmpleadora is null).Destinatarios!.Select(d => d.ContactoId);
        async Task<IEnumerable<Guid>> Aceptados(Guid? centroId) =>
            (await agenda.ResolverAsync(_cliente.Id, centroId, [_tipo.Id])).Select(d => d.ContactoId);

        (await Ofrecidos(_centro.Id)).Should().Equal(delCentro.Id);
        (await Ofrecidos(_centro.Id)).Should().Equal(await Aceptados(_centro.Id));
        (await Ofrecidos(null)).Should().Equal(delCliente.Id);
        (await Ofrecidos(null)).Should().Equal(await Aceptados(null));
    }

    // ---- Centro 360: la «última reclamación» del Cliente ve las dos vías ----

    private Task<UltimaReclamacionClienteDto?> UltimaDelCliente(AlcanceDatosServiceFalso? alcance = null) =>
        new ObtenerUltimaReclamacionClienteQueryHandler(_reclamaciones, alcance ?? new AlcanceDatosServiceFalso(), Destinos(),
                new CurrentUserServiceFalso(Guid.NewGuid(), "GestorCae"))
            .Handle(new ObtenerUltimaReclamacionClienteQuery(_cliente.Id), CancellationToken.None);

    [Fact]
    public async Task La_ultima_reclamacion_del_Cliente_incluye_la_enviada_a_la_Empresa_empleadora_de_sus_Trabajadores()
    {
        var documento = DocumentoQueVence(_anaSevilla);
        var conversacion = Guid.NewGuid();
        var enviada = ReclamacionDocumental.ParaEmpresaEmpleadora(
            _contratista.Id, Guid.NewGuid(), CorreoSevilla, DateTime.UtcNow.AddDays(-2), [documento.Id], conversacion);
        _reclamaciones.Lista.Add(enviada);

        var ultima = await UltimaDelCliente();

        ultima.Should().NotBeNull("el Cliente no recibió nada: la reclamación fue a la Empresa que emplea a sus Trabajadores");
        ultima!.Id.Should().Be(enviada.Id);
        ultima.TotalDocumentos.Should().Be(1);
        ultima.ConversacionId.Should().Be(conversacion);
    }

    [Fact]
    public async Task La_mas_reciente_de_las_dos_vias_es_la_ultima_del_Cliente()
    {
        var documento = DocumentoQueVence(_anaSevilla);
        var alCliente = ReclamacionDocumental.ParaCliente(_cliente.Id, Guid.NewGuid(), "compras@cliente.example", DateTime.UtcNow.AddDays(-5), [Guid.NewGuid()]);
        var aLaEmpresa = ReclamacionDocumental.ParaEmpresaEmpleadora(_contratista.Id, Guid.NewGuid(), CorreoSevilla, DateTime.UtcNow.AddDays(-1), [documento.Id]);
        _reclamaciones.Lista.AddRange([alCliente, aLaEmpresa]);

        (await UltimaDelCliente())!.Id.Should().Be(aLaEmpresa.Id);

        var maReciente = ReclamacionDocumental.ParaCliente(_cliente.Id, Guid.NewGuid(), "compras@cliente.example", DateTime.UtcNow, [Guid.NewGuid()]);
        _reclamaciones.Lista.Add(maReciente);

        (await UltimaDelCliente())!.Id.Should().Be(maReciente.Id);
    }

    [Fact]
    public async Task Una_reclamacion_de_documentos_de_la_propia_Empresa_no_es_rastro_del_Cliente()
    {
        DocumentoQueVence(_anaSevilla);
        _reclamaciones.Lista.Add(ReclamacionDocumental.ParaEmpresa(
            _contratista.Id, Guid.NewGuid(), "agenda@contratista.example", DateTime.UtcNow.AddDays(-1), [Guid.NewGuid()]));

        (await UltimaDelCliente()).Should().BeNull();
    }

    [Fact]
    public async Task La_reclamacion_a_una_Empresa_fuera_del_alcance_de_gestion_no_aparece_en_el_rastro_del_Cliente()
    {
        var documento = DocumentoQueVence(_anaSevilla);
        _reclamaciones.Lista.Add(ReclamacionDocumental.ParaEmpresaEmpleadora(
            _contratista.Id, Guid.NewGuid(), CorreoSevilla, DateTime.UtcNow.AddDays(-1), [documento.Id]));

        (await UltimaDelCliente(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsParaGestion: []))).Should().BeNull();
    }

    [Fact]
    public async Task La_reclamacion_de_Trabajadores_de_otro_Cliente_no_es_rastro_de_este()
    {
        var otroCliente = Empresa.CrearComoCliente("Otro SA", "B12345674", false, null, null);
        var otroCentro = new Centro(otroCliente.Id, _contratista.Id, "Centro Sur");
        _centros.ListaCentros.Add(otroCentro);
        var trabajador = Trabajador.DeEmpresa(_contratista.Id, "Eva", "Pérez", "00000004G");
        _trabajadores.ListaTrabajadores.Add(trabajador);
        _asignaciones.ListaAsignaciones.Add(new Asignacion(trabajador.Id, otroCentro.Id, new DateOnly(2026, 1, 1)));
        var documento = DocumentoQueVence(trabajador);
        _reclamaciones.Lista.Add(ReclamacionDocumental.ParaEmpresaEmpleadora(
            _contratista.Id, Guid.NewGuid(), CorreoSevilla, DateTime.UtcNow.AddDays(-1), [documento.Id]));

        (await UltimaDelCliente()).Should().BeNull();
    }

    [Fact]
    public async Task El_rastro_nombra_a_la_Empresa_y_solo_cuenta_las_lineas_de_Trabajadores_del_Cliente()
    {
        var otroCliente = Empresa.CrearComoCliente("Otro SA", "B12345674", false, null, null);
        var otroCentro = new Centro(otroCliente.Id, _contratista.Id, "Centro Sur");
        _centros.ListaCentros.Add(otroCentro);
        var eva = Trabajador.DeEmpresa(_contratista.Id, "Eva", "Pérez", "00000004G");
        _trabajadores.ListaTrabajadores.Add(eva);
        _asignaciones.ListaAsignaciones.Add(new Asignacion(eva.Id, otroCentro.Id, new DateOnly(2026, 1, 1)));
        var deAna = DocumentoQueVence(_anaSevilla);
        var deEva = DocumentoQueVence(eva);
        _reclamaciones.Lista.Add(ReclamacionDocumental.ParaEmpresaEmpleadora(
            _contratista.Id, Guid.NewGuid(), CorreoSevilla, DateTime.UtcNow.AddDays(-1), [deAna.Id, deEva.Id]));

        var ultima = await UltimaDelCliente();

        ultima!.TotalDocumentos.Should().Be(1, "el documento de Eva es de otro Cliente");
        ultima.EmpresaEmpleadoraNombre.Should().Be(_contratista.RazonSocial);
    }

    [Fact]
    public async Task Un_Trabajador_dado_de_baja_del_Cliente_no_trae_su_rastro()
    {
        var documento = DocumentoQueVence(_anaSevilla);
        _asignaciones.ListaAsignaciones.Single(a => a.TrabajadorId == _anaSevilla.Id).DarDeBaja(new DateOnly(2026, 2, 1));
        _reclamaciones.Lista.Add(ReclamacionDocumental.ParaEmpresaEmpleadora(
            _contratista.Id, Guid.NewGuid(), CorreoSevilla, DateTime.UtcNow.AddDays(-1), [documento.Id]));

        (await UltimaDelCliente()).Should().BeNull();
    }
}