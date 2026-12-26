// Batería DualSense - indicador de batería del control de PS5 en la bandeja de Windows.
// Liviano: consulta cada 20 segundos. Doble clic en el ícono abre la ventana con todos los dispositivos.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Text;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

[assembly: System.Reflection.AssemblyTitle("Batería DualSense")]
[assembly: System.Reflection.AssemblyProduct("Batería DualSense")]
[assembly: System.Reflection.AssemblyVersion("3.2.0.0")]

// ---- Registro de errores: se guarda en un archivo para poder revisarlos ----
static class Registro
{
    static readonly object bloqueo = new object();
    static DateTime ultimo = DateTime.MinValue; static string ultimoTexto;
    public static string Archivo { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BateriaDualSense", "registro de errores.txt"); } }

    public static void Error(string donde, Exception ex)
    {
        if (ex == null) return;
        try
        {
            lock (bloqueo)
            {
                string texto = donde + ": " + ex.GetType().Name + " - " + ex.Message;
                // No llenar el archivo con el mismo error repetido muchas veces por segundo
                if (texto == ultimoTexto && (DateTime.Now - ultimo).TotalSeconds < 60) return;
                ultimo = DateTime.Now; ultimoTexto = texto;
                Directory.CreateDirectory(Path.GetDirectoryName(Archivo));
                var fi = new FileInfo(Archivo);
                if (fi.Exists && fi.Length > 300000) File.Delete(Archivo);   // no dejar que crezca sin límite
                File.AppendAllText(Archivo, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + texto + Environment.NewLine + ex.StackTrace + Environment.NewLine + Environment.NewLine);
            }
        }
        catch { }
    }
}

static class Program
{
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int pid);

    [STAThread]
    static void Main()
    {
        bool nuevo;
        bool actualizado = Array.IndexOf(Environment.GetCommandLineArgs(), "--actualizado") >= 0;
        var m = new Mutex(true, "BateriaDualSense_InstanciaUnica", out nuevo);
        // Recién actualizado: esperar a que la versión anterior termine de cerrarse
        for (int i = 0; !nuevo && actualizado && i < 40; i++) { Thread.Sleep(250); try { nuevo = m.WaitOne(0); } catch (AbandonedMutexException) { nuevo = true; } }
        using (m)
        {
            if (!nuevo)
            {
                // Ya está abierta: pedirle que muestre la ventana
                if (!actualizado) try { AllowSetForegroundWindow(-1); using (var ev = EventWaitHandle.OpenExisting("BateriaDualSense_Mostrar")) ev.Set(); } catch { }
                return;
            }
            Actualizador.Limpiar();
            try { SetProcessDPIAware(); } catch { }
            // Nunca mostrar el cartel de error de Windows: si algo falla, el programa sigue funcionando
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => Registro.Error("Ventana", e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Registro.Error("General", e.ExceptionObject as Exception);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            AppBandeja.CorregirInicio();
            bool alPrender = Array.IndexOf(Environment.GetCommandLineArgs(), "--inicio") >= 0;
            var app = new AppBandeja();
            if (!actualizado && !alPrender)
            {
                // La abriste vos: mostrar la ventana (al prender la PC queda solo en la barra)
                var t0 = new System.Windows.Forms.Timer { Interval = 600 };
                t0.Tick += (s, e) => { t0.Stop(); t0.Dispose(); try { app.AbrirSinTapar(false); } catch (Exception ex) { Registro.Error("Abrir la ventana", ex); } };
                t0.Start();
            }
            if (actualizado)
            {
                // Recién actualizado: abrir la ventana en Novedades para ver qué cambió
                var t = new System.Windows.Forms.Timer { Interval = 800 };
                t.Tick += (s, e) => { t.Stop(); t.Dispose(); try { app.AbrirSinTapar(true); } catch (Exception ex) { Registro.Error("Abrir Novedades", ex); } };
                t.Start();
            }
            Application.Run(app);
        }
    }
}
class EstadoControl
{
    public bool Conectado;
    public int Porcentaje;     // 0-100
    public bool Cargando;
    public bool Lleno;
    public bool Bluetooth;
    public bool Edge;
    public string Puerto;      // "USB 3.0", "USB 2.0"...
    public string Ruta, Clave, Nombre;
    public byte[] Entrada;     // palancas y botones en esta lectura
}

// Categorías y pantallas de la ventana
static class Cat
{
    public const int Todos = 0, Controles = 1, Auriculares = 2, Teclados = 3, Mouse = 4, Otros = 5, Config = 6, Agregar = 7, Detalle = 8, Prueba = 9, Juegos = 10, Botones = 11, Cargas = 12, Alcance = 13, Cartel = 14;
}

class Dispositivo
{
    public string Nombre;
    public int Categoria;
    public string Conexion;
    public int Porcentaje;
    public bool Cargando, Lleno;
    public string Clave, Ruta;     // solo DualSense
    public bool EsDualSense;
    public string Restante;        // "Quedan ~3 h"
    public string Direccion;       // dirección Bluetooth (12 letras/números) si se conoce
    public bool Desconectado;      // control conocido que no está conectado (se muestra en gris)
    public DateTime Visto;         // última vez que se vio conectado
}

class AppBandeja : ApplicationContext
{
    const string NombreRun = "BateriaDualSense";
    const string ClaveRun = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ClaveApp = @"Software\BateriaDualSense";

    readonly NotifyIcon icono = new NotifyIcon();
    readonly ContextMenuStrip menu = new ContextMenuStrip();
    readonly ToolStripMenuItem itemEstado;
    readonly System.Windows.Forms.Timer reloj = new System.Windows.Forms.Timer();
    readonly TaskScheduler hiloUI;
    IntPtr hIconActual = IntPtr.Zero;
    bool ocupado;
    DateTime inicioLectura;
    string firmaIcono = "";
    List<Dispositivo> ultimos = new List<Dispositivo>();
    Ventana ventana;
    EscuchaDispositivos escucha;
    readonly System.Windows.Forms.Timer vigia = new System.Windows.Forms.Timer { Interval = 2000 };
    readonly System.Windows.Forms.Timer microfono = new System.Windows.Forms.Timer { Interval = 40 };
    int pidRecordado;

    void Vigilar()
    {
        // ¿Empezó o terminó el modo noche?
        bool noche = EsNoche();
        if (noche != nocheAntes) { nocheAntes = noche; ReaplicarTodas(); }
        RevisarPausa();
        string nombre, ruta;
        string exe = Juegos.Adelante(out nombre, out ruta);
        if (!Juegos.EsJuegoPosible(exe)) exe = null;
        if (exe == JuegoAdelante) return;
        JuegoAdelante = exe;
        foreach (var kv in seguimiento) if (kv.Value.Conectado) ReaplicarLuz(kv.Key);
        AplicarGatillosJuego();

        // Recordatorio: abriste un juego que ya jugaste con el control y tiene poca batería
        if (exe != null && LeerInt("Recordatorio", 1) != 0)
        {
            JuegoInfo j;
            Juegos.Cargar();
            if (Juegos.Lista.TryGetValue(exe, out j) && j.Total >= 300)
            {
                int pid = 0;
                try { foreach (var pr in System.Diagnostics.Process.GetProcessesByName(exe)) { pid = pr.Id; pr.Dispose(); break; } } catch { }
                if (pid != pidRecordado)
                {
                    pidRecordado = pid;
                    foreach (var kv in seguimiento)
                        if (kv.Value.Conectado && !kv.Value.Cargando && kv.Value.Porcentaje < 30)
                        {
                            try { AvisoFlotante.Mostrar("Cargá el control antes de jugar", j.Nombre + " · el control tiene " + kv.Value.Porcentaje + "%.", 0); } catch { }
                            break;
                        }
                }
            }
        }
    }

    // ---- Pausa para descansar: aviso tras muchas horas seguidas jugando ----
    DateTime inicioSesion = DateTime.MinValue, ultimaActividadGlobal = DateTime.MinValue;
    public static DateTime ProximaPausa = DateTime.MinValue;   // para mostrarlo en la batería sobre el juego
    int pausasAvisadas;

    void RevisarPausa()
    {
        int minutos = MinutosPausa();
        var ahora = DateTime.Now;
        // Si estuvo más de 10 min sin usar el control, la sesión empieza de nuevo
        if (ultimaActividadGlobal == DateTime.MinValue || (ahora - ultimaActividadGlobal).TotalMinutes > 10) { inicioSesion = DateTime.MinValue; pausasAvisadas = 0; ProximaPausa = DateTime.MinValue; return; }
        if (inicioSesion == DateTime.MinValue) inicioSesion = ultimaActividadGlobal;
        if (minutos <= 0) { ProximaPausa = DateTime.MinValue; return; }
        ProximaPausa = inicioSesion.AddMinutes(minutos * (pausasAvisadas + 1));
        double jugados = (ahora - inicioSesion).TotalMinutes;
        if (jugados >= minutos * (pausasAvisadas + 1))
        {
            pausasAvisadas++;
            try { AvisoFlotante.Mostrar("Llevás " + Juegos.Horas((int)jugados * 60) + " jugando", "¿Una pausa? Estirate y tomá un poco de agua.", 3); } catch { }
        }
    }

    // Minutos entre avisos de pausa (0 = apagado). Antes se guardaba en horas.
    public static int MinutosPausa()
    {
        if (LeerInt("PausaActiva", -1) == 0) return 0;
        int m = LeerInt("PausaMin", -1);
        if (m < 0) m = LeerInt("Pausa", 0) * 60;
        return m;
    }

    // ---- Perfiles: guardar varias opciones juntas y cambiarlas de una vez ----
    public class Perfil { public string Nombre; public int Color = -1; public bool Ahorro, Leds; public int Gatillos; }

    public static List<Perfil> LeerPerfiles()
    {
        var l = new List<Perfil>();
        try
        {
            using (var k = Registry.CurrentUser.OpenSubKey(ClaveApp))
            {
                var v = k == null ? null : k.GetValue("Perfiles") as string;
                if (string.IsNullOrEmpty(v)) return l;
                foreach (var linea in v.Split('\n'))
                {
                    var p = linea.Split('|');
                    if (p.Length < 5) continue;
                    var pf = new Perfil { Nombre = Encoding.UTF8.GetString(Convert.FromBase64String(p[0])) };
                    int.TryParse(p[1], out pf.Color); pf.Ahorro = p[2] == "1"; pf.Leds = p[3] == "1"; int.TryParse(p[4], out pf.Gatillos);
                    l.Add(pf);
                }
            }
        }
        catch { }
        return l;
    }

    public static void GuardarPerfiles(List<Perfil> l)
    {
        var sb = new StringBuilder();
        foreach (var p in l)
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(p.Nombre ?? ""))).Append('|').Append(p.Color).Append('|')
              .Append(p.Ahorro ? 1 : 0).Append('|').Append(p.Leds ? 1 : 0).Append('|').Append(p.Gatillos);
        }
        try { using (var k = Registry.CurrentUser.CreateSubKey(ClaveApp)) k.SetValue("Perfiles", sb.ToString()); } catch { }
    }

    public void UsarPerfil(int i)
    {
        var l = LeerPerfiles();
        if (i < 0 || i >= l.Count) return;
        var p = l[i];
        foreach (var kv in seguimiento)
        {
            GuardarColor(kv.Key, p.Color);
            GuardarAhorro(kv.Key, p.Ahorro);
            GuardarInt("LedsBateria_" + kv.Key, p.Leds ? 1 : 0);
        }
        GuardarInt("GatilloPerfil", p.Gatillos);
        GuardarInt("PerfilActivo", i);
        ReaplicarTodas();
        ReaplicarGatillos();
        try { AvisoFlotante.Mostrar("Perfil: " + p.Nombre, "Se aplicó a los controles conectados.", 3); } catch { }
        if (ventana != null && !ventana.IsDisposed) ventana.Invalidate();
    }

    public void SiguientePerfil()
    {
        var l = LeerPerfiles();
        if (l.Count == 0) return;
        UsarPerfil((LeerInt("PerfilActivo", -1) + 1) % l.Count);
    }

    // ---- Gatillos adaptativos según el juego que está adelante ----
    int gatillosAplicados = 0;
    public void AplicarGatillosJuego()
    {
        int tipo = JuegoAdelante == null ? 0 : LeerInt("Gatillo_" + JuegoAdelante, 0);
        if (tipo == 0) tipo = LeerInt("GatilloPerfil", 0);   // si el juego no tiene uno propio, el del perfil
        if (tipo == gatillosAplicados) return;
        gatillosAplicados = tipo;
        foreach (var kv in seguimiento)
            if (kv.Value.Conectado) { var r = kv.Value.Ruta; int t = tipo; Task.Factory.StartNew(() => { try { DualSense.EfectoGatillos(r, t); } catch { } }); }
    }
    public void ReaplicarGatillos() { gatillosAplicados = -1; AplicarGatillosJuego(); }

    // ---- Atajos con el control (Create + botón) ----
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    static void Tecla(byte vk) { keybd_event(vk, 0, 0, UIntPtr.Zero); keybd_event(vk, 0, 2, UIntPtr.Zero); }
    readonly Dictionary<string, int> botonesAnteriores = new Dictionary<string, int>();

    void RevisarAtajos(string clave, DualSense.EnVivo l)
    {
        int hat = l.B0 & 0x0F;
        int ahora = ((l.B1 & 0x10) != 0 ? 0x01 : 0)                // Create (antes era PS, que Steam usa para apagar el control)
            | ((hat == 7 || hat == 0 || hat == 1) ? 0x02 : 0)        // ↑
            | ((hat == 3 || hat == 4 || hat == 5) ? 0x04 : 0)        // ↓
            | ((hat == 5 || hat == 6 || hat == 7) ? 0x08 : 0)        // ←
            | ((hat == 1 || hat == 2 || hat == 3) ? 0x10 : 0)        // →
            | ((l.B0 & 0x10) != 0 ? 0x20 : 0)                        // □
            | ((l.B0 & 0x80) != 0 ? 0x40 : 0)                        // △
            | ((l.B0 & 0x40) != 0 ? 0x80 : 0)                        // ○
            | ((l.B1 & 0x02) != 0 ? 0x100 : 0);                      // R1
        int antes;
        botonesAnteriores.TryGetValue(clave, out antes);
        botonesAnteriores[clave] = ahora;
        if ((ahora & 0x01) == 0) return;                            // sin Create apretado, nada
        int nuevos = ahora & ~antes;
        if ((nuevos & 0x02) != 0) Tecla(0xAF);                       // subir volumen
        if ((nuevos & 0x04) != 0) Tecla(0xAE);                       // bajar volumen
        if ((nuevos & 0x08) != 0) Tecla(0xB1);                       // canción anterior
        if ((nuevos & 0x10) != 0) Tecla(0xB0);                       // canción siguiente
        if ((nuevos & 0x80) != 0) Tecla(0xB3);                       // pausa / reproducir
        if ((nuevos & 0x40) != 0 && !LeerIntRapidoPred("PanelRapido", true)) AlternarCartel();   // (si el panel está activo, ya lo atiende él)
        if ((nuevos & 0x100) != 0) SiguientePerfil();                // siguiente perfil
        if ((nuevos & 0x20) != 0)                                    // captura de pantalla (Windows + Impr Pant)
        {
            keybd_event(0x5B, 0, 0, UIntPtr.Zero); keybd_event(0x2C, 0, 0, UIntPtr.Zero);
            keybd_event(0x2C, 0, 2, UIntPtr.Zero); keybd_event(0x5B, 0, 2, UIntPtr.Zero);
        }
    }

    // ---- Botón de silencio del control = micrófono de la PC ----
    readonly Dictionary<string, DualSense.EnVivo> lectores = new Dictionary<string, DualSense.EnVivo>();
    readonly Dictionary<string, bool> muteAnterior = new Dictionary<string, bool>();
    bool ledMic, micActivoAntes;

    public void RevisarModoMicrofono()
    {
        bool mic = LeerInt("Microfono", 0) != 0;
        bool activo = mic || LeerInt("AtajosControl", 0) != 0 || LeerInt("ContarBotones", 0) != 0 || LeerInt("PanelRapido", 1) != 0;
        // Arrancar un lector por cada control conectado; frenar los que sobran
        foreach (var kv in new List<KeyValuePair<string, DualSense.EnVivo>>(lectores))
        {
            Seguimiento sg;
            if (!activo || !seguimiento.TryGetValue(kv.Key, out sg) || !sg.Conectado || !kv.Value.Activo) { kv.Value.Detener(); lectores.Remove(kv.Key); }
        }
        if (activo)
            foreach (var kv in seguimiento)
                if (kv.Value.Conectado && !lectores.ContainsKey(kv.Key) && kv.Value.Ruta != null)
                {
                    var l = new DualSense.EnVivo(); l.Iniciar(kv.Value.Ruta); lectores[kv.Key] = l;
                    ledMic = !Microfono.Silenciado();   // fuerza a sincronizar la luz
                }
        if (activo && !microfono.Enabled) microfono.Start();
        if (!activo && microfono.Enabled) microfono.Stop();
        if (!mic && micActivoAntes)
            foreach (var kv in seguimiento) if (kv.Value.Conectado) { var r = kv.Value.Ruta; Task.Factory.StartNew(() => { try { DualSense.LuzMicrofono(r, false); } catch { } }); }
        micActivoAntes = mic;
    }

    int cuentaMic;
    // Leer el ajuste 25 veces por segundo del registro sería un desperdicio: se guarda un rato
    readonly Dictionary<string, KeyValuePair<DateTime, bool>> cacheAjustes = new Dictionary<string, KeyValuePair<DateTime, bool>>();
    bool LeerIntRapidoPred(string nombre, bool pred)
    {
        KeyValuePair<DateTime, bool> v;
        string k = nombre + "#";
        if (cacheAjustes.TryGetValue(k, out v) && (DateTime.Now - v.Key).TotalSeconds < 2) return v.Value;
        bool b = LeerInt(nombre, pred ? 1 : 0) != 0;
        cacheAjustes[k] = new KeyValuePair<DateTime, bool>(DateTime.Now, b);
        return b;
    }

    bool LeerIntRapido(string nombre)
    {
        KeyValuePair<DateTime, bool> v;
        if (cacheAjustes.TryGetValue(nombre, out v) && (DateTime.Now - v.Key).TotalSeconds < 2) return v.Value;
        bool b = LeerInt(nombre, 0) != 0;
        cacheAjustes[nombre] = new KeyValuePair<DateTime, bool>(DateTime.Now, b);
        return b;
    }
    void RevisarMicrofono()
    {
        bool mic = LeerIntRapido("Microfono"), atajos = LeerIntRapido("AtajosControl"), contar = LeerIntRapido("ContarBotones");
        bool panelActivo = LeerIntRapidoPred("PanelRapido", true);
        foreach (var kv in lectores)
        {
            if (!kv.Value.Recibiendo) continue;
            if (contar) Botones.Contar(kv.Key, kv.Value);
            if (panelActivo) RevisarPanel(kv.Key, kv.Value);
            if (atajos) RevisarAtajos(kv.Key, kv.Value);
            if (!mic) continue;
            bool apretado = (kv.Value.B2 & 0x04) != 0, antes;
            muteAnterior.TryGetValue(kv.Key, out antes);
            muteAnterior[kv.Key] = apretado;
            if (apretado && !antes) { Microfono.Alternar(); cuentaMic = 0; }
        }
        // Cada ~1 s (o al apretar) sincronizar la luz naranja del botón con el estado real del micrófono
        if (mic && cuentaMic-- <= 0)
        {
            cuentaMic = 25;
            bool sil = Microfono.Silenciado();
            if (sil != ledMic)
            {
                ledMic = sil;
                foreach (var kv in seguimiento) if (kv.Value.Conectado) { var r = kv.Value.Ruta; Task.Factory.StartNew(() => { try { DualSense.LuzMicrofono(r, sil); } catch { } }); }
            }
        }
    }

    // ---- Buscar el control: vibra y la luz parpadea unos segundos ----
    public void Buscar(string clave)
    {
        Seguimiento s;
        if (!seguimiento.TryGetValue(clave, out s) || !s.Conectado) return;
        string ruta = s.Ruta;
        int col = ColorDeseado(clave, s.Porcentaje); bool ahorro = LeerAhorro(clave) || EsNoche(); int leds = LedsBateria(clave, s.Porcentaje);
        new Thread(() =>
        {
            try
            {
                for (int i = 0; i < 8; i++)
                {
                    DualSense.Vibrar(ruta, 255, 255); DualSense.EnviarLuz(ruta, 0xFFFFFF, false); Thread.Sleep(350);
                    DualSense.Vibrar(ruta, 0, 0); DualSense.EnviarLuz(ruta, 0x000000, false); Thread.Sleep(300);
                }
                DualSense.EnviarLuz(ruta, col, ahorro, leds);   // volver a la luz de antes
            }
            catch { }
        }) { IsBackground = true }.Start();
    }

    public void ApagarControl(string clave)
    {
        Task.Factory.StartNew(() => { try { DualSense.Apagar(clave); } catch (Exception ex) { Registro.Error("Apagar", ex); } })
            .ContinueWith(t => { espera.Stop(); espera.Start(); }, hiloUI);
    }

    public void ReaplicarTodas() { foreach (var kv in new List<string>(seguimiento.Keys)) ReaplicarLuz(kv); }

    // Opciones del menú de cada tarjeta
    // Qué hacer al terminar de cargar (una sola vez). El orden es el que se guarda.
    public static readonly string[] OpcionesAlCargar = { "No hacer nada", "Suspender la PC", "Apagar la PC", "Apagar el control" };

    public void Operar(Dispositivo d, int op)
    {
        if (op == 0) { Buscar(d.Clave); return; }
        if (op == 1) { ApagarControl(d.Clave); return; }
        if (op == 5) { Conocidos.Olvidar(d.Clave); if (ventana != null && !ventana.IsDisposed) ventana.PonerDatos(Conocidos.ConFantasmas(ultimos)); return; }
        if (op != 3 && op != 4) return;
        string dir = d.Direccion, nombre = d.Nombre;
        Task.Factory.StartNew(() =>
        {
            try { bool ok = op == 3 ? RadioBT.Desconectar(dir) : RadioBT.Quitar(dir); if (ok && op == 4) Conocidos.Olvidar(dir); return ok; }
            catch (Exception ex) { Registro.Error(op == 3 ? "Desconectar" : "Quitar de Bluetooth", ex); return false; }
        }).ContinueWith(t =>
        {
            try
            {
                if (op == 3) AvisoFlotante.Mostrar(t.Result ? "Se desconectó " + nombre : "No se pudo desconectar " + nombre,
                    t.Result ? "Para usarlo de nuevo, encendelo." : "Probá desde el Bluetooth de Windows.", t.Result ? 3 : 1);
                else AvisoFlotante.Mostrar(t.Result ? "Se quitó " + nombre : "No se pudo quitar " + nombre,
                    t.Result ? "Para volver a usarlo, vinculalo desde Agregar dispositivo." : "Probá desde el Bluetooth de Windows.", t.Result ? 3 : 1);
            }
            catch { }
            espera.Stop(); espera.Start();
        }, hiloUI);
    }

    public bool EsBluetooth(string clave) { Seguimiento s; return seguimiento.TryGetValue(clave, out s) && s.Conectado && s.Bluetooth; }
    CartelFijo cartel;
    public bool CartelVisible { get { return cartel != null && !cartel.IsDisposed && cartel.Visible2; } }

    // Ctrl+Alt+B: muestra u oculta la batería fija encima del juego
    public void AlternarCartel()
    {
        try
        {
            if (cartel == null || cartel.IsDisposed) cartel = new CartelFijo();
            if (cartel.Visible2) cartel.Ocultar();
            else { cartel.Mostrar(ultimos); Actualizar(); }
            GuardarInt("CF_Visible", cartel.Visible2 ? 1 : 0);   // la próxima vez que abra, quedan igual
        }
        catch { }
    }

    // Ajustes simples guardados (números)
    public static int LeerInt(string nombre, int predeterminado)
    {
        try { using (var k = Registry.CurrentUser.OpenSubKey(ClaveApp)) { var v = k == null ? null : k.GetValue(nombre); return v is int ? (int)v : predeterminado; } }
        catch { return predeterminado; }
    }

    public static void GuardarInt(string nombre, int valor)
    {
        try { using (var k = Registry.CurrentUser.CreateSubKey(ClaveApp)) k.SetValue(nombre, valor); } catch { }
    }

    public static string LeerTexto(string nombre, string predeterminado)
    {
        try { using (var k = Registry.CurrentUser.OpenSubKey(ClaveApp)) { var v = k == null ? null : k.GetValue(nombre) as string; return v ?? predeterminado; } }
        catch { return predeterminado; }
    }

    public static void GuardarTexto(string nombre, string valor)
    {
        try { using (var k = Registry.CurrentUser.CreateSubKey(ClaveApp)) k.SetValue(nombre, valor ?? ""); } catch { }
    }

    public static void BorrarValor(string nombre)
    {
        try { using (var k = Registry.CurrentUser.CreateSubKey(ClaveApp)) k.DeleteValue(nombre, false); } catch { }
    }

    // Tema de la ventana: 0 automático (como Windows), 1 oscuro, 2 claro
    public static int LeerTema()
    {
        try { using (var k = Registry.CurrentUser.OpenSubKey(ClaveApp)) { var v = k == null ? null : k.GetValue("Tema"); return v == null ? 0 : Math.Max(0, Math.Min(2, (int)v)); } }
        catch { return 0; }
    }

    public static void GuardarTema(int t)
    {
        try { using (var k = Registry.CurrentUser.CreateSubKey(ClaveApp)) k.SetValue("Tema", t); } catch { }
    }

    public static bool TemaEsClaro(int tema)
    {
        if (tema == 1) return false;
        if (tema == 2) return true;
        try
        {
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
            { var v = k == null ? null : k.GetValue("AppsUseLightTheme"); return v != null && (int)v == 1; }
        }
        catch { return false; }
    }

    public static bool AtajoActivado()
    {
        try { using (var k = Registry.CurrentUser.OpenSubKey(ClaveApp)) { var v = k == null ? null : k.GetValue("Atajo"); return v == null || (int)v != 0; } }
        catch { return true; }
    }

    public void CambiarAtajo()
    {
        bool nuevo = !AtajoActivado();
        try { using (var k = Registry.CurrentUser.CreateSubKey(ClaveApp)) k.SetValue("Atajo", nuevo ? 1 : 0); } catch { }
        if (escucha != null) escucha.ActivarAtajo(nuevo);
        if (!nuevo && cartel != null && !cartel.IsDisposed) { cartel.Ocultar(); GuardarInt("CF_Visible", 0); }
    }
    readonly System.Windows.Forms.Timer espera = new System.Windows.Forms.Timer { Interval = 900 }; // espera que Windows termine de instalar el aparato
    bool pendiente;

    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("psapi.dll")] static extern bool EmptyWorkingSet(IntPtr h);

    public AppBandeja()
    {
        itemEstado = new ToolStripMenuItem("Buscando control...") { Enabled = false };
        var itemAbrir = new ToolStripMenuItem("Abrir", null, (s, e) => AbrirVentana());
        itemAbrir.Font = new Font(itemAbrir.Font, FontStyle.Bold);
        menu.Items.Add(itemEstado);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(itemAbrir);
        menu.Items.Add(new ToolStripMenuItem("Actualizar ahora", null, (s, e) => Actualizar()));
        menu.Items.Add(new ToolStripMenuItem("Widgets sobre el juego (Ctrl+Alt+B)", null, (s, e) => AlternarCartel()));
        menu.Items.Add(new ToolStripMenuItem("Panel rápido (Create + Options)", null, (s, e) => AlternarPanel()));
        var itemCargar = new ToolStripMenuItem("Al terminar de cargar");
        menu.Items.Add(itemCargar);
        var itemActualizar = new ToolStripMenuItem("Actualizar", null, (s, e) => InstalarActualizacion()) { Visible = false };
        menu.Items.Add(itemActualizar);
        var itemPerfiles = new ToolStripMenuItem("Perfil");
        menu.Items.Add(itemPerfiles);
        menu.Opening += (s, e) =>
        {
          try
          {
            itemPerfiles.DropDownItems.Clear();
            var l = LeerPerfiles(); int act = LeerInt("PerfilActivo", -1);
            for (int i = 0; i < l.Count; i++) { int ii = i; itemPerfiles.DropDownItems.Add(new ToolStripMenuItem(l[i].Nombre, null, (s2, e2) => UsarPerfil(ii)) { Checked = i == act }); }
            if (l.Count == 0) itemPerfiles.DropDownItems.Add(new ToolStripMenuItem("Creá perfiles en Configuración → Perfiles") { Enabled = false });
            itemCargar.DropDownItems.Clear();
            int ac = LeerInt("AlCargar", 0);
            string[] ops = OpcionesAlCargar;
            for (int i = 0; i < ops.Length; i++) { int ii = i; itemCargar.DropDownItems.Add(new ToolStripMenuItem(ops[i], null, (s2, e2) => GuardarInt("AlCargar", ii)) { Checked = ac == i }); }
            itemActualizar.Visible = Actualizador.Nueva != null;
            itemActualizar.Text = "Actualizar a la versión " + Actualizador.Nueva;
          }
          catch (Exception ex) { Registro.Error("Menú", ex); } // el menú se abre igual, con Salir siempre disponible
        };
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Salir", null, (s, e) => Salir()));

        // El menú es un control de Windows Forms: a partir de acá existe el contexto de la interfaz.
        hiloUI = TaskScheduler.FromCurrentSynchronizationContext();

        // Si los widgets estaban visibles cuando se cerró la app, volver a mostrarlos
        if (LeerInt("CF_Visible", 0) == 1)
        {
            var tw = new System.Windows.Forms.Timer { Interval = 2500 };
            tw.Tick += (s, e) => { tw.Stop(); tw.Dispose(); try { if (!CartelVisible) AlternarCartel(); } catch (Exception ex) { Registro.Error("Mostrar los widgets al abrir", ex); } };
            tw.Start();
        }
        // Si la abrís otra vez (doble clic en el programa) estando ya abierta, se muestra la ventana
        var hiloMostrar = new Thread(() =>
        {
            try
            {
                using (var ev = new EventWaitHandle(false, EventResetMode.AutoReset, "BateriaDualSense_Mostrar"))
                    while (true) { ev.WaitOne(); var h = hiloUI; Task.Factory.StartNew(() => { try { AbrirVentana(); } catch { } }, CancellationToken.None, TaskCreationOptions.None, h); }
            }
            catch { }
        }) { IsBackground = true };
        hiloMostrar.Start();

        ConfigurarPrimeraVez();

        icono.ContextMenuStrip = menu;
        icono.Text = "Batería DualSense";
        PonerIcono(new EstadoControl());
        icono.Visible = true;
        icono.MouseDoubleClick += (s, e) => { if (e.Button == MouseButtons.Left) AbrirVentana(); };

        // Reaccionar al instante cuando se enchufa o desenchufa algo
        escucha = new EscuchaDispositivos();
        espera.Tick += (s, e) => { espera.Stop(); Actualizar(); };
        escucha.Cambio += () => { espera.Stop(); espera.Start(); RadioBT.Consultar(); };
        LectorRL.Iniciar();
        escucha.Atajo += () => AlternarCartel();
        if (AtajoActivado()) escucha.ActivarAtajo(true);

        // Cada 2 segundos: ¿qué juego está adelante? (para la luz por juego y el recordatorio)
        vigia.Tick += (s, e) => { try { Vigilar(); } catch (Exception ex) { Registro.Error("Vigilar juego", ex); } };
        vigia.Start();
        microfono.Tick += (s, e) => RevisarMicrofono();
        RevisarModoMicrofono();

        // Buscar actualizaciones: a los 30 s de abrir y después cada 20 minutos
        var actualiz = new System.Windows.Forms.Timer { Interval = 30000 };
        actualiz.Tick += (s, e) => { actualiz.Interval = 20 * 60 * 1000; BuscarActualizacion(false); };
        icono.BalloonTipClicked += (s, e) => { try { AbrirNovedades(); } catch { } };
        actualiz.Start();

        reloj.Interval = 20000;
        reloj.Tick += (s, e) => Actualizar();
        reloj.Start();
        Actualizar();
    }

    public List<Dispositivo> Ultimos { get { return ultimos; } }

    string versionAvisada;
    public void BuscarActualizacion(bool manual)
    {
        if (Actualizador.Buscando) return;
        Task.Factory.StartNew(() => Actualizador.Buscar()).ContinueWith(t =>
        {
            bool hay = !t.IsFaulted && t.Result;
            // Avisar una sola vez por cada versión nueva: cartel de la app y notificación de Windows
            if (hay && !manual && Actualizador.Nueva != versionAvisada)
            {
                versionAvisada = Actualizador.Nueva;
                try { AvisoFlotante.Mostrar("Hay una versión nueva", "Batería DualSense " + Actualizador.Nueva + ". Se instala desde Configuración → Datos.", 3); } catch { }
                try { icono.ShowBalloonTip(10000, "Batería DualSense " + Actualizador.Nueva, "Hay una versión nueva. Tocá acá para verla e instalarla.", ToolTipIcon.Info); } catch { }
            }
            if (ventana != null && !ventana.IsDisposed) ventana.Invalidate();
        }, hiloUI);
    }

    public void InstalarActualizacion()
    {
        if (Actualizador.Descargando || Actualizador.UrlNueva == null) return;
        if (ventana != null && !ventana.IsDisposed) ventana.Invalidate();
        Task.Factory.StartNew(() => Actualizador.Actualizar()).ContinueWith(t =>
        {
            if (!t.IsFaulted && t.Result) Salir();   // la versión nueva ya se está abriendo
            else if (ventana != null && !ventana.IsDisposed) ventana.Invalidate();
        }, hiloUI);
    }
    public void AbrirVentanaPublica() { AbrirVentana(); }

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
    // ¿Estás jugando? (un juego adelante o cualquier cosa en pantalla completa que no sea esta app)
    public static bool EnJuego()
    {
        try
        {
            string nombre, ruta;
            if (Juegos.EsJuegoPosible(Juegos.Adelante(out nombre, out ruta))) return true;
            IntPtr h = GetForegroundWindow(); if (h == IntPtr.Zero) return false;
            uint pid; GetWindowThreadProcessId(h, out pid);
            if (pid == (uint)System.Diagnostics.Process.GetCurrentProcess().Id) return false;
            RECT r; if (!GetWindowRect(h, out r)) return false;
            var m = Screen.FromHandle(h).Bounds;
            return r.L <= m.Left && r.T <= m.Top && r.R >= m.Right && r.B >= m.Bottom;
        }
        catch { return false; }
    }

    // Abrir algo solo (sin que lo pidas): si estás jugando no tapa el juego, avisa con una notificación
    public void AbrirSinTapar(bool novedades)
    {
        if (EnJuego())
        {
            try { icono.ShowBalloonTip(8000, "Batería DualSense " + Actualizador.Version, novedades ? "Se actualizó. Tocá acá para ver qué hay de nuevo." : "Ya está abierta. Tocá acá para ver la ventana.", ToolTipIcon.Info); } catch { }
            return;
        }
        if (novedades) AbrirNovedades(); else AbrirVentana();
    }
    public void AbrirNovedades() { AbrirVentana(); if (ventana != null) ventana.MostrarNovedades(); }

    // ---- Panel rápido (Create + Options) ----
    PanelRapido panel;
    CuentaRegresiva cuenta;
    readonly Dictionary<string, int> panelAnterior = new Dictionary<string, int>();
    public void AlternarPanel()
    {
        try
        {
            if (panel == null || panel.IsDisposed) panel = new PanelRapido(this);
            if (panel.Visible) panel.Cerrar(); else panel.Abrir();
        }
        catch { }
    }

    readonly Dictionary<string, DateTime> mantenido = new Dictionary<string, DateTime>();
    DateTime ultimaRepeticion = DateTime.MinValue;

    void RevisarPanel(string clave, DualSense.EnVivo l)
    {
        int hat = l.B0 & 0x0F;
        int m = ((hat == 7 || hat == 0 || hat == 1) ? 1 : 0) | ((hat == 3 || hat == 4 || hat == 5) ? 2 : 0)
              | ((hat == 5 || hat == 6 || hat == 7) ? 4 : 0) | ((hat == 1 || hat == 2 || hat == 3) ? 8 : 0)
              | ((l.B0 & 0x20) != 0 ? 16 : 0) | ((l.B0 & 0x40) != 0 ? 32 : 0)
              | ((l.B1 & 0x20) != 0 ? 64 : 0) | ((l.B1 & 0x10) != 0 ? 128 : 0)    // 128 = Create
              | ((l.B0 & 0x80) != 0 ? 256 : 0)                                       // 256 = △
              | ((l.B0 & 0x10) != 0 ? 512 : 0);                                      // 512 = □
        // La palanca izquierda también sirve para moverse
        if (l.LY < 50) m |= 1; if (l.LY > 205) m |= 2; if (l.LX < 50) m |= 4; if (l.LX > 205) m |= 8;
        int antes; panelAnterior.TryGetValue(clave, out antes); panelAnterior[clave] = m;
        int nuevos = m & ~antes;
        if ((nuevos & 32) != 0 && cuenta != null && !cuenta.IsDisposed && cuenta.Visible) { cuenta.Cancelar(); return; }   // ○ cancela el apagado
        if ((m & 128) != 0 && (nuevos & 64) != 0) { AlternarPanel(); return; }   // Create + Options
        if ((m & 128) != 0 && (nuevos & 256) != 0) { AlternarCartel(); return; } // Create + △: funciona siempre, como el panel
        if (panel == null || panel.IsDisposed || !panel.Visible || (m & 128) != 0) return;
        // Botones rápidos dentro del panel: △ batería en el juego, □ encontrar el control
        if ((nuevos & 256) != 0) { panel.Boton("triangulo"); return; }
        if ((nuevos & 512) != 0) { panel.Boton("cuadrado"); return; }
        // Mantener ↑ o ↓ apretado recorre la lista rápido
        int dir = m & 3;
        if (dir != 0 && (nuevos & 3) == 0)
        {
            DateTime desde; mantenido.TryGetValue(clave, out desde);
            if (desde != DateTime.MinValue && (DateTime.Now - desde).TotalMilliseconds > 380 && (DateTime.Now - ultimaRepeticion).TotalMilliseconds > 110)
            { ultimaRepeticion = DateTime.Now; panel.Boton((dir & 1) != 0 ? "arriba" : "abajo"); }
        }
        if ((nuevos & 3) != 0) mantenido[clave] = DateTime.Now;
        if (dir == 0) mantenido.Remove(clave);
        if ((nuevos & 1) != 0) panel.Boton("arriba");
        if ((nuevos & 2) != 0) panel.Boton("abajo");
        if ((nuevos & 4) != 0) panel.Boton("izq");
        if ((nuevos & 8) != 0) panel.Boton("der");
        if ((nuevos & 16) != 0) panel.Boton("x");
        if ((nuevos & 32) != 0) panel.Boton("o");
    }

    // ---- Ventana ----
    void AbrirVentana()
    {
        if (ventana == null || ventana.IsDisposed)
        {
            ventana = new Ventana(this);
            ventana.PonerDatos(Conocidos.ConFantasmas(ultimos));
            ventana.FormClosed += (s, e) =>
            {
                ventana = null;
                try { EmptyWorkingSet(GetCurrentProcess()); } catch { } // al cerrar, libera memoria
            };
            ventana.Show();
            Actualizar();
        }
        if (ventana.WindowState == FormWindowState.Minimized) ventana.WindowState = FormWindowState.Normal;
        ventana.Centrar();
        // Traerla adelante de todo (aunque la app esté en segundo plano)
        ventana.TopMost = true; ventana.TopMost = false;
        ventana.Activate();
    }

    public void Actualizar()
    {
        // Si una lectura quedó trabada más de 20 s, se deja de esperarla
        if (ocupado && (DateTime.Now - inicioLectura).TotalSeconds < 20) { pendiente = true; return; }
        ocupado = true;
        inicioLectura = DateTime.Now;
        Task.Factory.StartNew(() =>
        {
            List<EstadoControl> ds;
            try { ds = DualSense.LeerTodos(); } catch (Exception ex) { Registro.Error("Leer control", ex); ds = new List<EstadoControl>(); }
            List<Dispositivo> bt;
            try { bt = Bluetooth.Leer(); } catch (Exception ex) { Registro.Error("Leer Bluetooth", ex); bt = new List<Dispositivo>(); }
            return Tuple.Create(ds, bt);
        }).ContinueWith(t =>
        {
            ocupado = false;
            var ds = t.IsFaulted ? new List<EstadoControl>() : t.Result.Item1;
            var bt = t.IsFaulted ? new List<Dispositivo>() : t.Result.Item2;
            try { Procesar(ds, bt); } catch (Exception ex) { Registro.Error("Procesar", ex); }
            if (pendiente) { pendiente = false; espera.Stop(); espera.Start(); }
        }, hiloUI);
    }

    // ---- Estado por cada control (se reconoce por su dirección única) ----
    class Seguimiento
    {
        public int Numero, Mostrado = -1, Candidato = -1, NivelAvisado;
        public DateTime CandidatoDesde, LlenoDesde = DateTime.MinValue;
        public bool AvisoCompleto = true, AvisoProlongado, Conectado, ColorAplicado, AvisoLento;
        public string LuzAplicada = "";
        public byte[] UltimaEntrada;
        public DateTime UltimaActividad = DateTime.Now;
        public string Ruta;
        public bool Bluetooth;
        public int Porcentaje;
        public bool Cargando;
    }
    readonly Dictionary<string, Seguimiento> seguimiento = new Dictionary<string, Seguimiento>();
    DateTime ultimoProceso = DateTime.MinValue;

    static bool HuboMovimiento(byte[] a, byte[] b)
    {
        if (a == null || b == null) return false;
        for (int i = 0; i < 4; i++) if (Math.Abs(a[i] - b[i]) > 14) return true;   // palancas
        for (int i = 4; i < 6; i++) if (Math.Abs(a[i] - b[i]) > 20) return true;   // gatillos
        for (int i = 6; i < 9; i++) if (a[i] != b[i]) return true;                  // botones
        return false;
    }

    Seguimiento Seg(string clave)
    {
        Seguimiento s;
        if (!seguimiento.TryGetValue(clave, out s))
        {
            s = new Seguimiento();
            int n = 1; while (seguimiento.Values.Any(x => x.Numero == n)) n++;
            s.Numero = n;
            seguimiento[clave] = s;
        }
        return s;
    }

    void Procesar(List<EstadoControl> controles, List<Dispositivo> bt)
    {
        // Los que se desconectaron
        foreach (var kv in seguimiento)
            if (kv.Value.Conectado && !controles.Exists(c => c.Clave == kv.Key))
            {
                kv.Value.Conectado = false; kv.Value.ColorAplicado = false; kv.Value.LuzAplicada = ""; kv.Value.Mostrado = -1; kv.Value.Candidato = -1;
                kv.Value.LlenoDesde = DateTime.MinValue;
                Historial.Registrar(kv.Key, 0, 3);
                Cargas.Registrar(kv.Key, false, false, false, 0, null);
            }

        var lista = new List<Dispositivo>();
        bool algunoActivo = false;
        controles.Sort((a, b) => Seg(a.Clave).Numero.CompareTo(Seg(b.Clave).Numero));
        foreach (var e in controles)
        {
            var s = Seg(e.Clave);
            s.Conectado = true;
            string baseNombre = e.Edge ? "DualSense Edge" : "DualSense";
            e.Nombre = s.Numero == 1 ? baseNombre : baseNombre + " " + s.Numero;
            Estabilizar(e, s);
            Historial.Registrar(e.Clave, e.Porcentaje, e.Lleno ? 2 : e.Cargando ? 1 : 0);
            Cargas.Registrar(e.Clave, true, e.Cargando, e.Lleno, e.Porcentaje, e.Bluetooth ? "Bluetooth" : (e.Puerto ?? "Cable USB"));
            s.Ruta = e.Ruta; s.Bluetooth = e.Bluetooth; s.Porcentaje = e.Porcentaje; s.Cargando = e.Cargando || e.Lleno;
            try { Conocidos.Visto(e.Clave, e.Nombre, e.Porcentaje); } catch (Exception ex) { Registro.Error("Controles conocidos", ex); }

            // ¿Se está usando? (cambiaron palancas o botones desde la lectura anterior)
            if (HuboMovimiento(s.UltimaEntrada, e.Entrada)) { s.UltimaActividad = DateTime.Now; algunoActivo = true; ultimaActividadGlobal = DateTime.Now; }
            if (e.Entrada != null) s.UltimaEntrada = e.Entrada;

            // Apagado automático por Bluetooth si quedó quieto
            int minutos = LeerInt("ApagadoAuto", 0);
            if (e.Bluetooth && minutos > 0 && (DateTime.Now - s.UltimaActividad).TotalMinutes >= minutos)
            {
                s.UltimaActividad = DateTime.Now;
                string clave = e.Clave;
                Task.Factory.StartNew(() => { try { DualSense.Apagar(clave); } catch (Exception ex) { Registro.Error("Apagar", ex); } });
            }

            // Luz: se aplica al conectarse y cada vez que cambia lo que corresponde mostrar
            bool recien = s.LuzAplicada == "";
            try {
            AplicarLuz(e, s, false);
            } catch (Exception ex) { Registro.Error("Luz", ex); }
            if (recien && gatillosAplicados > 0) { var r = e.Ruta; int t = gatillosAplicados; Task.Factory.StartNew(() => { try { DualSense.EfectoGatillos(r, t); } catch { } }); }

            try {
            Avisos(e, s);
            } catch (Exception ex) { Registro.Error("Avisos", ex); }
            lista.Add(new Dispositivo
            {
                Nombre = e.Nombre, Categoria = Cat.Controles, EsDualSense = true, Clave = e.Clave, Ruta = e.Ruta,
                Direccion = RadioBT.EsDireccion(e.Clave) ? e.Clave : null,
                Conexion = e.Bluetooth ? "Bluetooth" : (e.Puerto ?? "Cable USB"),
                Porcentaje = e.Porcentaje, Cargando = e.Cargando, Lleno = e.Lleno,
                Restante = Historial.Restante(e.Clave, e.Porcentaje, e.Cargando, e.Lleno)
            });
        }
        foreach (var d in bt)
        {
            // Evitar mostrar dos veces un DualSense conectado por Bluetooth
            if (controles.Exists(c => c.Bluetooth) && d.Nombre.IndexOf("Wireless Controller", StringComparison.OrdinalIgnoreCase) >= 0) continue;
            lista.Add(d);
        }

        // Horas de juego: si el control se está usando, sumar el tiempo al juego que está adelante
        var ahora = DateTime.Now;
        if (algunoActivo && ultimoProceso != DateTime.MinValue)
        try
        {
            string nombre, ruta;
            string exe = Juegos.Adelante(out nombre, out ruta);
            int seg = (int)Math.Min(30, (ahora - ultimoProceso).TotalSeconds);
            if (Juegos.EsJuegoPosible(exe) && seg > 0) Juegos.Sumar(exe, nombre, ruta, seg);
        }
        catch (Exception ex) { Registro.Error("Horas de juego", ex); }
        ultimoProceso = ahora;

        // Ícono de la barra: el control con menos batería (el que más importa)
        EstadoControl principal = null;
        foreach (var e in controles) if (principal == null || e.Porcentaje < principal.Porcentaje) principal = e;
        try { Mostrar(principal ?? new EstadoControl(), controles); } catch (Exception ex) { Registro.Error("Icono", ex); }

        ultimos = lista;
        try { RevisarModoMicrofono(); } catch (Exception ex) { Registro.Error("Lectores", ex); }
        if (cartel != null && !cartel.IsDisposed) cartel.Actualizar(lista);
        if (ventana != null && !ventana.IsDisposed) ventana.PonerDatos(Conocidos.ConFantasmas(lista));
        else { try { EmptyWorkingSet(GetCurrentProcess()); } catch { } }
    }

    // ---- Estabilizar el porcentaje (el control lo calcula por voltaje y salta al enchufar/desenchufar) ----
    static void Estabilizar(EstadoControl e, Seguimiento s)
    {
        // "Carga completa": al instante solo si ya estaba en 90% o más; si no, se confirma 30 s como cualquier salto
        if (e.Lleno && (s.Mostrado < 0 || s.Mostrado >= 90)) { s.Mostrado = 100; s.Candidato = -1; e.Porcentaje = 100; return; }
        int p = e.Lleno ? 100 : e.Porcentaje;
        if (s.Mostrado < 0) { s.Mostrado = p; s.Candidato = -1; return; }   // primera lectura

        bool cargando = e.Cargando || e.Lleno;
        bool valido = p != s.Mostrado
            && !(cargando && p < s.Mostrado)     // cargando: no baja
            && !(!cargando && p > s.Mostrado);   // descargando: no sube
        if (!valido) s.Candidato = -1;
        else if (s.Candidato != p) { s.Candidato = p; s.CandidatoDesde = DateTime.Now; }
        else if ((DateTime.Now - s.CandidatoDesde).TotalSeconds >= 30) { s.Mostrado = p; s.Candidato = -1; }
        e.Porcentaje = s.Mostrado;
        if (e.Lleno && s.Mostrado < 100) { e.Lleno = false; e.Cargando = true; }   // todavía sin confirmar: se muestra "cargando"
    }

    // Color que corresponde según la opción elegida (-2 = según la batería)
    public static string JuegoAdelante;   // lo actualiza cada 2 segundos el vigilante de juegos

    public static int ColorDeseado(string clave, int porcentaje)
    {
        if (JuegoAdelante != null)
        {
            int cj = LeerInt("LuzJuego_" + JuegoAdelante, -1);
            if (cj >= 0) return cj;   // luz elegida para este juego
        }
        int col = LeerColor(clave);
        if (col != -2) return col;
        // Degradé: rojo (0%) → naranja → amarillo (50%) → verde (100%)
        double t = Math.Max(0, Math.Min(1, porcentaje / 100.0));
        int r, g;
        if (t < 0.5) { r = 255; g = (int)(255 * (t / 0.5)); } else { r = (int)(255 * (1 - (t - 0.5) / 0.5)); g = 255; }
        return (r << 16) | (g << 8) | 30;
    }

    void AplicarLuz(EstadoControl e, Seguimiento s, bool forzar)
    {
        int col = ColorDeseado(e.Clave, e.Porcentaje);
        bool ahorro = LeerAhorro(e.Clave) || EsNoche();
        int leds = LedsBateria(e.Clave, e.Porcentaje);
        string firma = col + "|" + ahorro + "|" + leds;
        if (!forzar && firma == s.LuzAplicada) return;
        bool primeraVez = s.LuzAplicada == "";
        s.LuzAplicada = firma;
        if (primeraVez && col == -1 && !ahorro && leds < 0) return;   // nada elegido: no tocar la luz del control
        var ruta = e.Ruta;
        Task.Factory.StartNew(() => { try { DualSense.EnviarLuz(ruta, col, ahorro, leds); } catch { } });
    }

    // Lo llama la ventana al cambiar color o ahorro
    public void ReaplicarLuz(string clave)
    {
        Seguimiento s;
        if (!seguimiento.TryGetValue(clave, out s) || !s.Conectado) return;
        var d = ultimos.Find(x => x.Clave == clave);
        if (d == null) return;
        AplicarLuz(new EstadoControl { Clave = clave, Ruta = d.Ruta, Porcentaje = d.Porcentaje }, s, true);
    }

    // Modo noche: luz tenue entre las horas elegidas
    public static bool EsNoche()
    {
        if (LeerInt("Noche", 0) == 0) return false;
        int desde = LeerInt("NocheDesde", 23), hasta = LeerInt("NocheHasta", 8), h = DateTime.Now.Hour;
        return desde == hasta ? true : desde < hasta ? (h >= desde && h < hasta) : (h >= desde || h < hasta);
    }
    bool nocheAntes;

    // Lucecitas de jugador como batería (opcional, por control): 1 a 5 encendidas
    public static int LedsBateria(string clave, int porcentaje)
    {
        if (LeerInt("LedsBateria_" + clave, 0) == 0) return -1;
        int n = porcentaje <= 20 ? 1 : porcentaje <= 40 ? 2 : porcentaje <= 60 ? 3 : porcentaje <= 80 ? 4 : 5;
        return (1 << n) - 1;
    }

    public static bool LeerAhorro(string clave)
    {
        try { using (var k = Registry.CurrentUser.OpenSubKey(ClaveApp)) { var v = k == null ? null : k.GetValue("Ahorro_" + clave); return v != null && (int)v != 0; } }
        catch { return false; }
    }

    public static void GuardarAhorro(string clave, bool si)
    {
        try { using (var k = Registry.CurrentUser.CreateSubKey(ClaveApp)) k.SetValue("Ahorro_" + clave, si ? 1 : 0); } catch { }
    }

    void Avisos(EstadoControl e, Seguimiento s)
    {
        // Batería baja: una vez al 20% y otra al 10% (por cada descarga)
        if (!e.Cargando && !e.Lleno && e.Porcentaje <= 20)
        {
            int nivel = e.Porcentaje <= 10 ? 10 : 20;
            if ((s.NivelAvisado == 0 || nivel < s.NivelAvisado) && AvisoActivado())
            {
                try { AvisoFlotante.Mostrar("Batería baja: " + e.Nombre, "Queda " + e.Porcentaje + "%. Se recomienda cargarlo.", nivel == 10 ? 1 : 0); } catch { }
                if (LeerInt("VibrarAviso", 1) != 0) DualSense.VibrarUnRato(e.Ruta, 180, 700);
            }
            if (s.NivelAvisado == 0 || nivel < s.NivelAvisado) s.NivelAvisado = nivel;
        }
        else if (e.Cargando || e.Lleno || e.Porcentaje >= 30) s.NivelAvisado = 0;

        // Carga completa (una vez por cada carga)
        bool completo = e.Lleno || (e.Cargando && e.Porcentaje >= 100);
        if (completo && !s.AvisoCompleto)
        {
            s.AvisoCompleto = true;
            int alCargar = LeerInt("AlCargar", 0);
            if (alCargar == 3)
            {
                // Apagar el control: solo se puede por Bluetooth (por cable, el cable lo mantiene prendido)
                GuardarInt("AlCargar", 0);
                if (EsBluetooth(e.Clave))
                {
                    string clave = e.Clave, nombre = e.Nombre;
                    Task.Factory.StartNew(() => { System.Threading.Thread.Sleep(3000); ApagarControl(clave); });
                    try { AvisoFlotante.Mostrar("Carga completa: " + nombre, "Se apaga el control, como pediste.", 2); } catch { }
                }
                else try { AvisoFlotante.Mostrar("Carga completa: " + e.Nombre, "No se pudo apagar: por cable se mantiene prendido. Desenchufalo.", 3); } catch { }
            }
            else if (alCargar > 0)
            {
                GuardarInt("AlCargar", 0);   // es de una sola vez
                try { cuenta = new CuentaRegresiva(alCargar == 2); cuenta.Iniciar(); } catch { }
            }
            if (CompletoActivado())
                try { AvisoFlotante.Mostrar("Batería completa", e.Nombre + " ya está al 100%.", 2); } catch { }
        }
        else if (!completo && e.Porcentaje < 100) s.AvisoCompleto = false;

        // Carga lenta: solo si empezó con poca batería, ya pasó 1 hora y lo que subió es menos de la mitad
        // de lo esperado. Se evita la parte final (más de 80%), donde todos los controles cargan más despacio,
        // y se pide una diferencia de al menos 20 puntos, porque el control informa la batería de a 10%.
        var ca = Cargas.Actual(e.Clave);
        if (ca != null && e.Cargando && !e.Lleno && ca.Desde <= 60 && e.Porcentaje < 80)
        {
            double min = (DateTime.Now - ca.Inicio).TotalMinutes;
            int cant; double normal = Cargas.MinutosCompleta(Cargas.De(e.Clave), out cant);
            double velNormal = cant >= 2 && normal > 0 ? 100 / normal : 100 / 180.0;      // % por minuto (3 h si no hay datos)
            double esperado = velNormal * min, subio = e.Porcentaje - ca.Desde;
            if (min >= 60 && esperado >= 20 && subio < esperado * 0.5 && !s.AvisoLento)
            {
                s.AvisoLento = true;
                if (LeerInt("AvisoLento", 1) != 0)
                    try { AvisoFlotante.Mostrar("Carga lenta: " + e.Nombre, "Carga más lento de lo normal. Probá con otro cable o puerto USB.", 0); } catch { }
            }
        }
        else s.AvisoLento = false;

        // Carga prolongada: más de 2 horas enchufado al 100%
        bool enchufadoLleno = completo && (e.Cargando || e.Lleno) && !e.Bluetooth;
        if (enchufadoLleno)
        {
            if (s.LlenoDesde == DateTime.MinValue) s.LlenoDesde = DateTime.Now;
            if (!s.AvisoProlongado && (DateTime.Now - s.LlenoDesde).TotalHours >= 2)
            {
                s.AvisoProlongado = true;
                if (ProlongadoActivado())
                    try { AvisoFlotante.Mostrar("Carga prolongada", e.Nombre + " lleva más de 2 h al 100%. Podés desconectarlo.", 3); } catch { }
            }
        }
        else { s.LlenoDesde = DateTime.MinValue; s.AvisoProlongado = false; }
    }

    void Mostrar(EstadoControl e, List<EstadoControl> todos)
    {
        string texto;
        if (todos.Count == 0) texto = "DualSense: no conectado";
        else if (todos.Count == 1)
        {
            string via = e.Bluetooth ? "Bluetooth" : (e.Puerto ?? "Cable USB");
            string carga = e.Lleno ? " · Carga completa" : e.Cargando ? " · Cargando" : "";
            texto = e.Nombre + ": " + e.Porcentaje + "%" + carga + " (" + via + ")";
        }
        else
        {
            var partes = new List<string>();
            foreach (var c in todos) partes.Add(c.Nombre + ": " + c.Porcentaje + "%" + (c.Cargando ? "+" : ""));
            texto = string.Join(" · ", partes.ToArray());
        }
        icono.Text = texto.Length > 63 ? texto.Substring(0, 62) + "…" : texto;
        itemEstado.Text = texto;
        PonerIcono(e);
    }

    // Animación del ícono de la barra: 12 cuadros preparados una sola vez, que van rotando
    const int CuadrosAnim = 12;
    readonly List<Icon> cuadros = new List<Icon>();
    readonly List<IntPtr> hCuadros = new List<IntPtr>();
    readonly System.Windows.Forms.Timer animBarra = new System.Windows.Forms.Timer { Interval = 120 };
    int cuadroActual;
    EstadoControl ultimoEstado = new EstadoControl();
    Icon iconoFijo;

    public void RefrescarIcono() { firmaIcono = ""; PonerIcono(ultimoEstado); }

    void BorrarCuadros()
    {
        animBarra.Stop();
        foreach (var c in cuadros) c.Dispose();
        foreach (var h in hCuadros) DestroyIcon(h);
        cuadros.Clear(); hCuadros.Clear();
    }

    Icon CrearIcono(int tam, EstadoControl e, float fase, out IntPtr h)
    {
        using (var bmp = new Bitmap(tam, tam))
        {
            using (var g = Graphics.FromImage(bmp)) DibujarIcono(g, tam, e, fase);
            h = bmp.GetHicon();
            using (var ic = Icon.FromHandle(h)) return (Icon)ic.Clone();
        }
    }

    void PonerIcono(EstadoControl e)
    {
        ultimoEstado = e;
        int tam = SystemInformation.SmallIconSize.Width;
        bool animar = e.Conectado && e.Cargando && !e.Lleno && LeerAnimacion() != 0;
        string firma = tam + "|" + e.Conectado + "|" + e.Porcentaje + "|" + e.Cargando + "|" + e.Lleno + "|" + animar + "|" + UmbralAmarillo + "|" + UmbralRojo;
        if (firma == firmaIcono) return; // no cambió nada: no redibujar
        firmaIcono = firma;
        animBarra.Stop();

        // Guardar los viejos para liberarlos recién cuando ya no se usan
        var viejos = new List<Icon>(cuadros); var hViejos = new List<IntPtr>(hCuadros);
        cuadros.Clear(); hCuadros.Clear();
        IntPtr hViejoFijo = hIconActual; hIconActual = IntPtr.Zero;

        if (animar)
        {
            if (animBarra.Tag == null)
            {
                animBarra.Tag = 1;
                animBarra.Tick += (s, ev) =>
                {
                    if (cuadros.Count == 0) { animBarra.Stop(); return; }
                    cuadroActual = (cuadroActual + 1) % cuadros.Count;
                    try { icono.Icon = cuadros[cuadroActual]; } catch { }
                };
            }
            for (int i = 0; i < CuadrosAnim; i++)
            {
                IntPtr h; cuadros.Add(CrearIcono(tam, e, i / (float)CuadrosAnim, out h)); hCuadros.Add(h);
            }
            cuadroActual = 0;
            icono.Icon = cuadros[0];
            animBarra.Start();
        }
        else
        {
            var anteriorFijo = iconoFijo;
            iconoFijo = CrearIcono(tam, e, -1, out hIconActual);
            icono.Icon = iconoFijo;
            if (anteriorFijo != null) anteriorFijo.Dispose();
        }

        foreach (var c in viejos) c.Dispose();
        foreach (var h in hViejos) DestroyIcon(h);
        if (hViejoFijo != IntPtr.Zero) DestroyIcon(hViejoFijo);
    }

    // Colores del ícono: amarillo por debajo de este %, rojo por debajo de este otro (los elige el usuario)
    public static int UmbralAmarillo { get { return LeerInt("IconoAmarillo", 50); } }
    public static int UmbralRojo { get { return Math.Min(LeerInt("IconoRojo", 30), UmbralAmarillo); } }

    public static void DibujarIcono(Graphics g, int tam, EstadoControl e, float fase = -1)
    {
        Color fondo, letra = Color.White;
        string txt;
        if (!e.Conectado) { fondo = Color.FromArgb(110, 110, 110); txt = "–"; }
        else
        {
            txt = e.Porcentaje.ToString();
            if (e.Cargando || e.Lleno) fondo = fase >= 0 ? Color.FromArgb(18, 52, 120) : Color.FromArgb(30, 120, 220); // azul: enchufado
            else if (e.Porcentaje >= UmbralAmarillo) fondo = Color.FromArgb(34, 150, 70);     // verde
            else if (e.Porcentaje >= UmbralRojo) { fondo = Color.FromArgb(240, 180, 0); letra = Color.Black; } // amarillo
            else fondo = Color.FromArgb(215, 40, 40);                              // rojo
        }

        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.Transparent);
        float r = tam * 0.22f;
        using (var camino = Dibujo.Redondeado(new RectangleF(0, 0, tam - 1, tam - 1), r))
        using (var pincel = new SolidBrush(fondo))
        using (var borde = new Pen(Color.FromArgb(160, 0, 0, 0), 1f))
        {
            g.FillPath(pincel, camino);
            g.DrawPath(borde, camino); // borde: se distingue en barra clara u oscura
        }

        if (fase >= 0)
        {
            // Cargando: un líquido celeste sube por el ícono en bucle
            using (var camino = Dibujo.Redondeado(new RectangleF(0, 0, tam - 1, tam - 1), r))
            {
                var est = g.Save();
                g.SetClip(camino);
                float nivel = tam * (1 - fase);
                var pts = new List<PointF>();
                for (float x = -1; x <= tam + 1; x += 1f)
                    pts.Add(new PointF(x, nivel + (float)Math.Sin(x * 0.7 + fase * Math.PI * 4) * tam * 0.06f));
                pts.Add(new PointF(tam + 1, tam + 1)); pts.Add(new PointF(-1, tam + 1));
                using (var b = new SolidBrush(Color.FromArgb(255, 40, 190, 255))) g.FillPolygon(b, pts.ToArray());
                g.Restore(est);
            }
            // Número con contorno oscuro para que se lea sobre cualquier color
            string t = e.Porcentaje >= 100 ? "99" : e.Porcentaje.ToString();
            float fsz = tam * 0.72f;
            using (var ff = new FontFamily("Segoe UI"))
            {
                GraphicsPath gp = null;
                while (true)
                {
                    gp = new GraphicsPath();
                    gp.AddString(t, ff, (int)FontStyle.Bold, fsz, PointF.Empty, StringFormat.GenericTypographic);
                    var bb = gp.GetBounds();
                    if (bb.Width <= tam - 3 || fsz < 6) break;
                    gp.Dispose(); fsz -= 0.5f;
                }
                var bnd = gp.GetBounds();
                using (var m = new Matrix()) { m.Translate((tam - bnd.Width) / 2f - bnd.X, (tam - bnd.Height) / 2f - bnd.Y); gp.Transform(m); }
                using (var borde = new Pen(Color.FromArgb(210, 10, 40, 90), Math.Max(2f, tam / 8f)) { LineJoin = LineJoin.Round }) g.DrawPath(borde, gp);
                using (var b = new SolidBrush(Color.White)) g.FillPath(b, gp);
                gp.Dispose();
            }
            return;
        }

        if (e.Conectado && e.Porcentaje >= 100)
        {
            // Batería llena: dibujo una pila completa en vez de "100"
            float w = tam * 0.62f, h = tam * 0.36f, x = (tam - w) / 2f - tam * 0.04f, y = (tam - h) / 2f;
            using (var b = new SolidBrush(letra))
            {
                g.FillRectangle(b, x, y, w, h);
                g.FillRectangle(b, x + w, y + h * 0.28f, tam * 0.08f, h * 0.44f);
            }
            return;
        }
        float fs = tam * 0.72f;
        using (var sf = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
        {
            sf.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.NoClip;
            Font f = null;
            try
            {
                while (true)
                {
                    f = new Font("Segoe UI", fs, FontStyle.Bold, GraphicsUnit.Pixel);
                    if (g.MeasureString(txt, f, PointF.Empty, StringFormat.GenericTypographic).Width <= tam - 2 || fs < 6) break;
                    f.Dispose(); fs -= 0.5f;
                }
                using (var b = new SolidBrush(letra))
                    g.DrawString(txt, f, b, new RectangleF(0, 0.5f, tam, tam), sf);
            }
            finally { if (f != null) f.Dispose(); }
        }
    }

    // ---- Configuración guardada ----
    void ConfigurarPrimeraVez()
    {
        try
        {
            using (var k = Registry.CurrentUser.CreateSubKey(ClaveApp))
            {
                if (k.GetValue("Configurado") == null)
                {
                    ActivarInicio(true); // por defecto arranca con Windows
                    k.SetValue("Configurado", 1);
                }
                else if (InicioActivado()) ActivarInicio(true); // por si se movió el programa de carpeta
            }
        }
        catch { }
    }

    // Las versiones viejas guardaban el inicio sin "--inicio": se corrige para que al prender la PC no abra la ventana
    public static void CorregirInicio()
    {
        try { using (var k = Registry.CurrentUser.OpenSubKey(ClaveRun, true)) { var v = k == null ? null : k.GetValue(NombreRun) as string; if (v != null && !v.Contains("--inicio")) k.SetValue(NombreRun, "\"" + Application.ExecutablePath + "\" --inicio"); } }
        catch { }
    }

    public static bool InicioActivado()
    {
        try { using (var k = Registry.CurrentUser.OpenSubKey(ClaveRun)) return k != null && k.GetValue(NombreRun) != null; }
        catch { return false; }
    }

    static void ActivarInicio(bool si)
    {
        using (var k = Registry.CurrentUser.CreateSubKey(ClaveRun))
        {
            if (si) k.SetValue(NombreRun, "\"" + Application.ExecutablePath + "\" --inicio");   // al prender la PC: queda en la barra
            else k.DeleteValue(NombreRun, false);
        }
    }

    public void ProbarAviso()
    {
        int p = 15;
        foreach (var d in ultimos) if (d.Categoria == Cat.Controles) { p = d.Porcentaje; break; }
        try { AvisoFlotante.Mostrar("Prueba de aviso", "DualSense: " + p + "% de batería.", 0); } catch { }
    }

    public void CambiarInicio() { try { ActivarInicio(!InicioActivado()); } catch { } }

    public static bool AvisoActivado()
    {
        try { using (var k = Registry.CurrentUser.OpenSubKey(ClaveApp)) { var v = k == null ? null : k.GetValue("AvisoBateriaBaja"); return v == null || (int)v != 0; } }
        catch { return true; }
    }

    public static int LeerAnimacion()
    {
        try { using (var k = Registry.CurrentUser.OpenSubKey(ClaveApp)) { var v = k == null ? null : k.GetValue("Animacion"); return v == null ? 4 : Math.Max(0, Math.Min(4, (int)v)); } }
        catch { return 4; }
    }

    public static void GuardarAnimacion(int i)
    {
        try { using (var k = Registry.CurrentUser.CreateSubKey(ClaveApp)) k.SetValue("Animacion", i); } catch { }
    }

    public static bool ProlongadoActivado()
    {
        try { using (var k = Registry.CurrentUser.OpenSubKey(ClaveApp)) { var v = k == null ? null : k.GetValue("AvisoCargaProlongada"); return v == null || (int)v != 0; } }
        catch { return true; }
    }

    public void CambiarProlongado()
    {
        try { using (var k = Registry.CurrentUser.CreateSubKey(ClaveApp)) k.SetValue("AvisoCargaProlongada", ProlongadoActivado() ? 0 : 1); } catch { }
    }

    // Color de la luz de cada control (-1 = original)
    public static int LeerColor(string clave)
    {
        try { using (var k = Registry.CurrentUser.OpenSubKey(ClaveApp)) { var v = k == null ? null : k.GetValue("Color_" + clave); return v == null ? -1 : (int)v; } }
        catch { return -1; }
    }

    public static void GuardarColor(string clave, int rgb)
    {
        try { using (var k = Registry.CurrentUser.CreateSubKey(ClaveApp)) k.SetValue("Color_" + clave, rgb); } catch { }
    }

    public static bool CompletoActivado()
    {
        try { using (var k = Registry.CurrentUser.OpenSubKey(ClaveApp)) { var v = k == null ? null : k.GetValue("AvisoCargaCompleta"); return v == null || (int)v != 0; } }
        catch { return true; }
    }

    public void CambiarCompleto()
    {
        try { using (var k = Registry.CurrentUser.CreateSubKey(ClaveApp)) k.SetValue("AvisoCargaCompleta", CompletoActivado() ? 0 : 1); } catch { }
    }

    public void CambiarAviso()
    {
        try { using (var k = Registry.CurrentUser.CreateSubKey(ClaveApp)) k.SetValue("AvisoBateriaBaja", AvisoActivado() ? 0 : 1); } catch { }
    }

    public void Salir()
    {
        reloj.Stop();
        espera.Stop();
        animBarra.Stop();
        vigia.Stop();
        microfono.Stop();
        foreach (var l in lectores.Values) l.Detener();
        LectorRL.Detener();
        Juegos.Guardar(true);
        Botones.Guardar(true);
        if (escucha != null) { escucha.ActivarAtajo(false); escucha.DestroyHandle(); }
        if (cartel != null && !cartel.IsDisposed) cartel.Close();
        if (panel != null && !panel.IsDisposed) panel.Close();
        if (ventana != null && !ventana.IsDisposed) ventana.Close();
        icono.Visible = false;
        icono.Dispose();
        BorrarCuadros();
        if (hIconActual != IntPtr.Zero) DestroyIcon(hIconActual);
        ExitThread();
    }
}

static class Dibujo
{
    public static GraphicsPath Redondeado(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
        if (d <= 0.5f) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}
// ---- Otros dispositivos Bluetooth: la batería que Windows ya conoce (la misma que muestra Configuración) ----
static class Bluetooth
{
    [StructLayout(LayoutKind.Sequential)]
    struct SP_DEVINFO_DATA { public int cbSize; public Guid Clase; public int DevInst; public IntPtr Reservado; }

    [StructLayout(LayoutKind.Sequential)]
    struct DEVPROPKEY { public Guid fmtid; public uint pid; public DEVPROPKEY(string g, uint p) { fmtid = new Guid(g); pid = p; } }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "SetupDiGetClassDevsW")]
    static extern IntPtr SetupDiGetClassDevs(IntPtr guid, string enumerador, IntPtr w, int flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiEnumDeviceInfo(IntPtr set, int idx, ref SP_DEVINFO_DATA d);
    [DllImport("setupapi.dll", SetLastError = true, EntryPoint = "SetupDiGetDevicePropertyW")]
    static extern bool SetupDiGetDeviceProperty(IntPtr set, ref SP_DEVINFO_DATA d, ref DEVPROPKEY k, out uint tipo, byte[] buf, int size, out int req, int flags);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "SetupDiGetDeviceInstanceIdW")]
    static extern bool SetupDiGetDeviceInstanceId(IntPtr set, ref SP_DEVINFO_DATA d, StringBuilder sb, int size, out int req);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    const int DIGCF_PRESENT = 0x2, DIGCF_ALLCLASSES = 0x4;

    static DEVPROPKEY KBateria = new DEVPROPKEY("104EA319-6EE2-4701-BD47-8DDBF425BBE5", 2);
    static DEVPROPKEY KNombre = new DEVPROPKEY("a45c254e-df1c-4efd-8020-67d146a850e0", 14);
    static DEVPROPKEY KDescripcion = new DEVPROPKEY("a45c254e-df1c-4efd-8020-67d146a850e0", 2);
    static DEVPROPKEY KConectado = new DEVPROPKEY("83DA6326-97A6-4088-9453-A1923F573B29", 15);
    static DEVPROPKEY KClaseBT = new DEVPROPKEY("2BD67D8B-8BEB-48D5-87E0-6CDA3428040A", 10);

    class Nodo { public string Id, Nombre, Direccion; public int Bateria = -1; public int Conectado = -1; public int ClaseBT = -1; }

    public static List<Dispositivo> Leer()
    {
        var nodos = new List<Nodo>();
        foreach (var en in new[] { "BTHENUM", "BTHLE", "BTHLEDevice" }) Juntar(en, nodos);

        // Datos del aparato "principal" (nombre real, si está conectado y qué tipo es), por dirección Bluetooth
        var principal = new Dictionary<string, Nodo>();
        foreach (var n in nodos)
        {
            string id = n.Id.ToUpperInvariant();
            if (n.Direccion != null && (id.StartsWith(@"BTHENUM\DEV_") || id.StartsWith(@"BTHLE\DEV_")))
                principal[n.Direccion] = n;
        }

        var porDireccion = new Dictionary<string, Dispositivo>();
        foreach (var n in nodos)
        {
            if (n.Bateria < 0 || n.Bateria > 100) continue;
            string clave = n.Direccion ?? n.Id;
            Nodo p;
            principal.TryGetValue(clave, out p);
            int conectado = n.Conectado >= 0 ? n.Conectado : (p != null ? p.Conectado : -1);
            if (conectado == 0) continue; // emparejado pero apagado: no mostrar
            string nombre = p != null && !string.IsNullOrEmpty(p.Nombre) ? p.Nombre : Limpiar(n.Nombre);
            if (string.IsNullOrEmpty(nombre)) continue;
            int clase = p != null && p.ClaseBT >= 0 ? p.ClaseBT : n.ClaseBT;

            var d = new Dispositivo
            {
                Nombre = nombre,
                Porcentaje = n.Bateria,
                Categoria = Categoria(nombre, clase),
                Conexion = n.Id.ToUpperInvariant().StartsWith("BTHLE") ? "Bluetooth LE" : "Bluetooth",
                Direccion = n.Direccion
            };
            Dispositivo ya;
            if (!porDireccion.TryGetValue(clave, out ya)) porDireccion[clave] = d;
        }
        var lista = new List<Dispositivo>(porDireccion.Values);
        lista.Sort((a, b) => string.Compare(a.Nombre, b.Nombre, StringComparison.CurrentCultureIgnoreCase));
        return lista;
    }

    static void Juntar(string enumerador, List<Nodo> nodos)
    {
        IntPtr set = SetupDiGetClassDevs(IntPtr.Zero, enumerador, IntPtr.Zero, DIGCF_ALLCLASSES | DIGCF_PRESENT);
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return;
        try
        {
            var buf = new byte[1024];
            var sb = new StringBuilder(512);
            for (int i = 0; ; i++)
            {
                var d = new SP_DEVINFO_DATA(); d.cbSize = Marshal.SizeOf(d);
                if (!SetupDiEnumDeviceInfo(set, i, ref d)) break;
                int req; uint tipo;
                var n = new Nodo();
                sb.Length = 0;
                n.Id = SetupDiGetDeviceInstanceId(set, ref d, sb, sb.Capacity, out req) ? sb.ToString() : "";
                var m = Regex.Matches(n.Id.ToUpperInvariant(), "[0-9A-F]{12}");
                if (m.Count > 0) n.Direccion = m[m.Count - 1].Value;

                if (SetupDiGetDeviceProperty(set, ref d, ref KBateria, out tipo, buf, buf.Length, out req, 0) && req >= 1) n.Bateria = buf[0];
                if (SetupDiGetDeviceProperty(set, ref d, ref KConectado, out tipo, buf, buf.Length, out req, 0) && req >= 1) n.Conectado = buf[0] != 0 ? 1 : 0;
                if (SetupDiGetDeviceProperty(set, ref d, ref KClaseBT, out tipo, buf, buf.Length, out req, 0) && req >= 4) n.ClaseBT = BitConverter.ToInt32(buf, 0);
                if (SetupDiGetDeviceProperty(set, ref d, ref KNombre, out tipo, buf, buf.Length, out req, 0) && req > 2)
                    n.Nombre = Encoding.Unicode.GetString(buf, 0, req).TrimEnd('\0');
                else if (SetupDiGetDeviceProperty(set, ref d, ref KDescripcion, out tipo, buf, buf.Length, out req, 0) && req > 2)
                    n.Nombre = Encoding.Unicode.GetString(buf, 0, req).TrimEnd('\0');
                nodos.Add(n);
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    static string Limpiar(string s)
    {
        if (s == null) return null;
        foreach (var suf in new[] { " Hands-Free AG Audio", " Hands-Free AG", " Hands-Free", " Avrcp Transport", " Stereo", " Manos libres" })
            if (s.EndsWith(suf, StringComparison.OrdinalIgnoreCase)) s = s.Substring(0, s.Length - suf.Length);
        return s.Trim();
    }

    public static int Categoria(string nombre, int clase)
    {
        if (clase > 0)
        {
            int mayor = (clase >> 8) & 0x1F, menor = (clase >> 2) & 0x3F;
            if (mayor == 4) return Cat.Auriculares;
            if (mayor == 5)
            {
                if ((menor & 0x0F) == 1 || (menor & 0x0F) == 2) return Cat.Controles;
                if ((menor & 0x30) == 0x10) return Cat.Teclados;
                if ((menor & 0x30) == 0x20) return Cat.Mouse;
            }
        }
        string n = nombre.ToLowerInvariant();
        if (Tiene(n, "controller", "gamepad", "joystick", "control", "dualsense", "dualshock")) return Cat.Controles;
        if (Tiene(n, "headphone", "headset", "buds", "earbud", "auricular", "airpods", "wh-", "wf-", "jbl", "audio")) return Cat.Auriculares;
        if (Tiene(n, "keyboard", "teclado", "keys")) return Cat.Teclados;
        if (Tiene(n, "mouse", "ratón", "raton", "mx ")) return Cat.Mouse;
        return Cat.Otros;
    }

    static bool Tiene(string s, params string[] p) { foreach (var x in p) if (s.Contains(x)) return true; return false; }
}

// ---- Bluetooth de la PC: saber si está encendido, encenderlo/apagarlo y quitar dispositivos ----
static class RadioBT
{
    // -2 todavía no se sabe, -1 la PC no tiene Bluetooth, 0 apagado, 1 encendido
    public static volatile int Estado = -2;
    public static volatile bool Cambiando;
    public static event Action Cambio;
    static int consultando;
    static DateTime ultimaConsulta = DateTime.MinValue;

    // Es la misma forma que usa Windows en Configuración (Windows.Devices.Radios), vía PowerShell oculto
    const string Script = @"
$ErrorActionPreference = 'Stop'
try {
Add-Type -AssemblyName System.Runtime.WindowsRuntime
$asTaskGeneric = ([System.WindowsRuntimeSystemExtensions].GetMethods() | ? { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]
Function Await($t, $tipo) { $a = $asTaskGeneric.MakeGenericMethod($tipo); $n = $a.Invoke($null, @($t)); $n.Wait(-1) | Out-Null; $n.Result }
[Windows.Devices.Radios.Radio,Windows.System.Devices,ContentType=WindowsRuntime] | Out-Null
[Windows.Devices.Radios.RadioAccessStatus,Windows.System.Devices,ContentType=WindowsRuntime] | Out-Null
[Windows.Devices.Radios.RadioState,Windows.System.Devices,ContentType=WindowsRuntime] | Out-Null
Await ([Windows.Devices.Radios.Radio]::RequestAccessAsync()) ([Windows.Devices.Radios.RadioAccessStatus]) | Out-Null
$radios = Await ([Windows.Devices.Radios.Radio]::GetRadiosAsync()) ([System.Collections.Generic.IReadOnlyList[Windows.Devices.Radios.Radio]])
$bt = $radios | ? { $_.Kind -eq 'Bluetooth' } | Select-Object -First 1
if ($bt -eq $null) { 'NINGUNO'; exit }
$accion = '##ACCION##'
if ($accion -ne 'VER') { Await ($bt.SetStateAsync($accion)) ([Windows.Devices.Radios.RadioAccessStatus]) | Out-Null; Start-Sleep -Milliseconds 400 }
'ESTADO=' + $bt.State
} catch { 'ERROR ' + $_ }
";

    static string Ejecutar(string accion)
    {
        string s = Script.Replace("##ACCION##", accion);
        string cod = Convert.ToBase64String(Encoding.Unicode.GetBytes(s));
        var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + cod)
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
        };
        using (var p = System.Diagnostics.Process.Start(psi))
        {
            var salida = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(20000)) { try { p.Kill(); } catch { } return "ERROR tiempo agotado"; }
            return salida.Result ?? "";
        }
    }

    static void Interpretar(string r)
    {
        if (r.Contains("NINGUNO")) Estado = -1;
        else if (r.Contains("ESTADO=On")) Estado = 1;
        else if (r.Contains("ESTADO=")) Estado = 0;   // Off o Disabled
        else if (r.Contains("ERROR")) Registro.Error("Bluetooth de la PC", new Exception(r.Trim()));
    }

    static void Avisar() { var c = Cambio; if (c != null) try { c(); } catch { } }

    // Pregunta el estado en segundo plano (como mucho una vez cada 3 s)
    public static void Consultar()
    {
        if (Cambiando || (DateTime.Now - ultimaConsulta).TotalSeconds < 3) return;
        if (Interlocked.Exchange(ref consultando, 1) == 1) return;
        ultimaConsulta = DateTime.Now;
        new Thread(() =>
        {
            try { int antes = Estado; Interpretar(Ejecutar("VER")); if (Estado != antes) Avisar(); }
            catch (Exception ex) { Registro.Error("Bluetooth de la PC", ex); }
            finally { Interlocked.Exchange(ref consultando, 0); }
        }) { IsBackground = true }.Start();
    }

    public static void Poner(bool encender)
    {
        if (Cambiando || Estado < 0) return;
        Cambiando = true;
        Estado = encender ? 1 : 0;   // se ve al instante; si falla, vuelve a como estaba
        Avisar();
        new Thread(() =>
        {
            try { Interpretar(Ejecutar(encender ? "On" : "Off")); }
            catch (Exception ex) { Registro.Error("Bluetooth de la PC", ex); }
            finally { Cambiando = false; ultimaConsulta = DateTime.Now; Avisar(); }
        }) { IsBackground = true }.Start();
    }

    // ---- Dispositivos ----
    [DllImport("bthprops.cpl", SetLastError = true)] static extern int BluetoothRemoveDevice(ref ulong direccion);

    public static bool EsDireccion(string s)
    {
        if (s == null || s.Length != 12) return false;
        foreach (char c in s) if (!Uri.IsHexDigit(c)) return false;
        return true;
    }

    // Corta la conexión (en el DualSense eso lo apaga)
    public static bool Desconectar(string direccion) { return EsDireccion(direccion) && DualSense.Apagar(direccion); }

    // Lo olvida: para volver a usarlo por Bluetooth hay que vincularlo de nuevo
    public static bool Quitar(string direccion)
    {
        if (!EsDireccion(direccion)) return false;
        ulong d = Convert.ToUInt64(direccion, 16);
        return BluetoothRemoveDevice(ref d) == 0;
    }
}

// ---- Controles conocidos: se muestran en gris ("fantasma") cuando están desconectados ----
static class Conocidos
{
    public class Dato { public string Clave, Nombre; public int Porcentaje; public DateTime Visto; }
    const string Clave = @"Software\BateriaDualSense";
    static Dictionary<string, Dato> datos;
    static DateTime ultimoGuardado = DateTime.MinValue;

    static void Cargar()
    {
        if (datos != null) return;
        datos = new Dictionary<string, Dato>();
        try
        {
            using (var k = Registry.CurrentUser.OpenSubKey(Clave))
            {
                string s = k == null ? null : k.GetValue("Conocidos") as string;
                if (string.IsNullOrEmpty(s)) return;
                foreach (var item in s.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var p = item.Split(new[] { '|' });
                    if (p.Length < 4 || !RadioBT.EsDireccion(p[0])) continue;
                    int porc; long t;
                    int.TryParse(p[2], out porc); long.TryParse(p[3], out t);
                    datos[p[0]] = new Dato { Clave = p[0], Nombre = p[1], Porcentaje = porc, Visto = t > 0 ? new DateTime(t) : DateTime.Now };
                }
            }
        }
        catch (Exception ex) { Registro.Error("Leer controles conocidos", ex); }
    }

    static void Guardar()
    {
        try
        {
            var sb = new StringBuilder();
            foreach (var d in datos.Values) sb.Append(d.Clave).Append('|').Append(d.Nombre.Replace("|", "").Replace(";", "")).Append('|').Append(d.Porcentaje).Append('|').Append(d.Visto.Ticks).Append(';');
            using (var k = Registry.CurrentUser.CreateSubKey(Clave)) k.SetValue("Conocidos", sb.ToString());
            ultimoGuardado = DateTime.Now;
        }
        catch (Exception ex) { Registro.Error("Guardar controles conocidos", ex); }
    }

    // Se llama con cada control conectado; guarda como mucho cada 60 s (o al instante si es nuevo o cambió el %)
    public static void Visto(string clave, string nombre, int porcentaje)
    {
        if (!RadioBT.EsDireccion(clave)) return;
        Cargar();
        Dato d; bool cambio = false;
        if (!datos.TryGetValue(clave, out d)) { d = new Dato { Clave = clave }; datos[clave] = d; cambio = true; }
        if (d.Nombre != nombre || d.Porcentaje != porcentaje) cambio = true;
        d.Nombre = nombre; d.Porcentaje = porcentaje; d.Visto = DateTime.Now;
        if (cambio || (DateTime.Now - ultimoGuardado).TotalSeconds > 60) Guardar();
    }

    public static void Olvidar(string clave) { Cargar(); if (datos.Remove(clave)) Guardar(); }

    // La lista conectada + los controles conocidos que no están conectados
    public static List<Dispositivo> ConFantasmas(List<Dispositivo> conectados)
    {
        Cargar();
        var lista = new List<Dispositivo>(conectados);
        foreach (var d in datos.Values)
        {
            if (conectados.Exists(c => c.Clave == d.Clave || (c.EsDualSense && c.Nombre == d.Nombre))) continue;
            lista.Add(new Dispositivo
            {
                Nombre = d.Nombre, Categoria = Cat.Controles, Conexion = "Desconectado", Porcentaje = d.Porcentaje,
                Clave = d.Clave, Direccion = d.Clave, Desconectado = true, Visto = d.Visto
            });
        }
        return lista;
    }

    public static string Hace(DateTime t)
    {
        var s = DateTime.Now - t;
        if (s.TotalMinutes < 1) return "recién";
        if (s.TotalMinutes < 60) return "hace " + (int)s.TotalMinutes + " min";
        if (s.TotalHours < 24) return "hace " + (int)s.TotalHours + " h";
        int dias = (int)s.TotalDays;
        return dias == 1 ? "ayer" : "hace " + dias + " días";
    }
}

// ---- Datos que puede mostrar la batería sobre el juego (se eligen en su propia pantalla) ----
static class DatosCartel
{
    public class Opcion { public string Texto, Clave; public int Pred; public Opcion(string t, string c, int p) { Texto = t; Clave = c; Pred = p; } }

    // Grupos tal como se ven en la pantalla de elección
    public static readonly string[] Grupos = { "Básicos", "Juego", "Internet", "PC" };
    public static readonly Opcion[][] Opciones =
    {
        new[] { new Opcion("Hora", "CF_Hora", 1), new Opcion("Fecha", "CF_Fecha", 0), new Opcion("Tiempo restante", "CF_Restante", 0), new Opcion("Otros aparatos", "CF_Otros", 0) },
        new[] { new Opcion("Este juego", "CF_Juego", 0), new Opcion("Total hoy", "CF_TotalHoy", 0), new Opcion("Cronómetro", "CF_Crono", 0), new Opcion("Próxima pausa", "CF_Pausa", 0), new Opcion("Rango RL", "CF_RL", 0) },
        new[] { new Opcion("Clima", "CF_Clima", 0), new Opcion("Dólar", "CF_Dolar", 0), new Opcion("Acción", "CF_Accion", 0), new Opcion("Bitcoin", "CF_Btc", 0) },
        new[] { new Opcion("CPU y RAM", "CF_PC", 0), new Opcion("Temperatura", "CF_Temp", 0), new Opcion("Ping", "CF_Ping", 0), new Opcion("Descarga", "CF_Red", 0), new Opcion("Notebook", "CF_Notebook", 0) },
    };

    public static readonly string[] TiposDolar = { "Blue", "Oficial", "MEP" };

    // ---- Rango de Rocket League (se elige a mano: el juego no deja que otros programas lo lean) ----
    public static readonly string[] ModosRL = { "1v1", "2v2", "3v3" };
    public static readonly string[] RangosRL = { "Sin rango",
        "Bronce I", "Bronce II", "Bronce III", "Plata I", "Plata II", "Plata III", "Oro I", "Oro II", "Oro III",
        "Platino I", "Platino II", "Platino III", "Diamante I", "Diamante II", "Diamante III",
        "Campeón I", "Campeón II", "Campeón III", "Gran Campeón I", "Gran Campeón II", "Gran Campeón III", "Supersonic Legend" };
    public static readonly string[] DivisionesRL = { "Div. I", "Div. II", "Div. III", "Div. IV" };
    public const string IcTrofeo = "\uF091";
    // Color de cada nivel: bronce, plata, oro, platino, diamante, campeón, gran campeón, SSL
    public static Color ColorRango(int r)
    {
        if (r <= 0) return Color.FromArgb(150, 160, 180);
        if (r <= 3) return Color.FromArgb(205, 127, 50);
        if (r <= 6) return Color.FromArgb(195, 200, 210);
        if (r <= 9) return Color.FromArgb(255, 200, 60);
        if (r <= 12) return Color.FromArgb(70, 210, 225);
        if (r <= 15) return Color.FromArgb(80, 140, 255);
        if (r <= 18) return Color.FromArgb(175, 100, 240);
        if (r <= 21) return Color.FromArgb(240, 70, 70);
        return Color.FromArgb(255, 255, 255);
    }
    public static int ModoRL { get { return Math.Max(0, Math.Min(2, AppBandeja.LeerInt("RL_Modo", 1))); } }
    public static int RangoRL(int modo) { return Math.Max(0, Math.Min(RangosRL.Length - 1, AppBandeja.LeerInt("RL_Rango_" + modo, 0))); }
    public static int DivRL(int modo) { return Math.Max(0, Math.Min(3, AppBandeja.LeerInt("RL_Div_" + modo, 0))); }
    // Puntos (MMR) que leyó la app de la pantalla final; int.MinValue = todavía no hay
    public static int PuntosRL(int modo) { return AppBandeja.LeerInt("RL_Pts_" + modo, int.MinValue); }
    public static int CambioRL(int modo) { return AppBandeja.LeerInt("RL_Cambio_" + modo, 0); }

    // Dónde empieza cada rango (aproximado, de las tablas de la comunidad; cambia un poco cada temporada).
    // Índices como RangosRL: 1 = Bronce I ... 22 = Supersonic Legend
    static readonly int[] Inicio1v1 = { 0, 95, 155, 215, 275, 335, 395, 455, 515, 575, 635, 695, 755, 815, 875, 935, 995, 1055, 1115, 1175, 1235, 1295, 1355 };
    static readonly int[] Inicio2v2 = { 0, 95, 155, 215, 275, 335, 395, 455, 515, 575, 635, 695, 755, 815, 902, 988, 1075, 1195, 1315, 1435, 1575, 1715, 1860 };
    static int Limite(int modo, int r, int d)   // dónde empieza la división d (0..3) del rango r
    {
        var t = modo == 0 ? Inicio1v1 : Inicio2v2;
        r = Math.Max(1, Math.Min(21, r));
        // Las divisiones no son parejas: se ajustó con partidas reales de cada modo
        var corte = modo == 0 ? new[] { 0, 0.07, 0.38, 0.70 } : new[] { 0, 0.30, 0.67, 0.87 };
        return t[r] + (int)Math.Round((t[r + 1] - t[r]) * corte[Math.Max(0, Math.Min(3, d))]);
    }

    // Aprende de tus partidas: el máximo visto en cada división y el mínimo visto en la siguiente
    public static void Aprender(int m, int r, int d, int pts)
    {
        string c = m + "_" + r + "_" + d;
        int max = AppBandeja.LeerInt("RL_Max_" + c, int.MinValue), min = AppBandeja.LeerInt("RL_Min_" + c, int.MaxValue);
        if (pts > max) AppBandeja.GuardarInt("RL_Max_" + c, pts);
        if (pts < min) AppBandeja.GuardarInt("RL_Min_" + c, pts);
    }

    // Cuánto falta para la división siguiente: puntos, nombre de lo que sigue y avance (0 a 1). false si no se sabe.
    public static bool FaltaRL(int m, out int falta, out string siguiente, out float avance)
    {
        falta = 0; siguiente = null; avance = 0;
        int r = RangoRL(m), d = DivRL(m), pts = PuntosRL(m);
        if (pts == int.MinValue || r <= 0 || r >= RangosRL.Length - 1) return false;
        int desde = Limite(m, r, d);
        int rs = d < 3 ? r : r + 1, ds = d < 3 ? d + 1 : 0;
        int meta = d < 3 ? Limite(m, r, d + 1) : Limite(m, r + 1, 0);
        // Corrige con lo que ya vio: la meta está por encima del máximo visto en tu división actual
        // y como mucho en el mínimo visto en la siguiente
        int max = AppBandeja.LeerInt("RL_Max_" + m + "_" + r + "_" + d, int.MinValue);
        int min = AppBandeja.LeerInt("RL_Min_" + m + "_" + rs + "_" + ds, int.MaxValue);
        if (max != int.MinValue && meta <= max) meta = max + 1;
        if (min != int.MaxValue && min > pts && meta > min) meta = min;
        falta = Math.Max(0, meta - pts);   // 0 = ya está en el límite: sube en cualquier momento
        siguiente = d < 3 ? DivisionesRL[d + 1] : RangosRL[r + 1];
        avance = meta > desde ? Math.Max(0f, Math.Min(1f, (pts - desde) / (float)(meta - desde))) : 0.9f;
        return true;
    }

    static readonly string[] RutasDolar = { "blue", "oficial", "bolsa" };
    public static readonly string[] Acciones = { "SPY", "AAPL", "MELI", "NVDA", "TSLA", "KO" };

    public static bool Activo(string clave)
    {
        foreach (var g in Opciones) foreach (var o in g) if (o.Clave == clave) return AppBandeja.LeerInt(clave, o.Pred) != 0;
        return false;
    }

    static readonly System.Globalization.CultureInfo AR = new System.Globalization.CultureInfo("es-AR");
    static string Num(double v, int dec) { return v.ToString("N" + dec, AR); }
    static string Variacion(double p) { return (p >= 0 ? "▲ " : "▼ ") + Num(Math.Abs(p), 1) + "%"; }

    static string Tiempo(int seg)
    {
        int min = Math.Max(0, seg) / 60;
        return min < 60 ? min + " min" : (min / 60) + " h " + (min % 60).ToString("00") + " min";
    }

    // ================= Internet (se actualiza en segundo plano, solo lo que está prendido) =================
    static string ciudad, dolar;
    static DateTime tClima, tDolar, tAccion, tBtc, tUbic;
    static double lat = -34.6, lon = -58.38;   // Buenos Aires si no se puede detectar
    static int buscando;
    public static string Ciudad { get { return ciudad; } }

    static string Bajar(string url)
    {
        ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;
        using (var w = new WebClient())
        {
            w.Encoding = Encoding.UTF8;
            w.Headers[HttpRequestHeader.UserAgent] = "Mozilla/5.0 BateriaDualSense";
            return w.DownloadString(url);
        }
    }
    static double NumJson(string json, string campo)
    {
        var m = Regex.Match(json, "\"" + campo + "\"\\s*:\\s*\"?(-?[0-9.]+(?:[eE][-+]?[0-9]+)?)");
        if (!m.Success) throw new Exception("Falta " + campo);
        return double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
    }
    static string TextoJson(string json, string campo)
    {
        var m = Regex.Match(json, "\"" + campo + "\"\\s*:\\s*\"([^\"]*)\"");
        return m.Success ? Regex.Unescape(m.Groups[1].Value) : null;
    }

    static string Cielo(int c)
    {
        if (c == 0) return "Despejado";
        if (c <= 2) return "Algo nublado";
        if (c == 3) return "Nublado";
        if (c == 45 || c == 48) return "Niebla";
        if (c >= 51 && c <= 57) return "Llovizna";
        if (c >= 61 && c <= 67) return "Lluvia";
        if (c >= 71 && c <= 77) return "Nieve";
        if (c >= 80 && c <= 82) return "Chaparrones";
        if (c >= 95) return "Tormenta";
        return "";
    }

    static void ActualizarInternet()
    {
        var ahora = DateTime.Now;
        if (Activo("CF_Clima") && (ahora - tClima).TotalMinutes > 10)
            try
            {
                if (tUbic == DateTime.MinValue)
                {
                    tUbic = ahora;
                    try
                    {
                        string u = Bajar("https://ipwho.is/");
                        lat = NumJson(u, "latitude"); lon = NumJson(u, "longitude"); ciudad = TextoJson(u, "city");
                    }
                    catch (Exception ex) { Registro.Error("Clima (ubicación)", ex); }
                }
                string j = Bajar("https://api.open-meteo.com/v1/forecast?latitude=" + lat.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + "&longitude=" + lon.ToString(System.Globalization.CultureInfo.InvariantCulture) + "&current=temperature_2m,weather_code");
                int i = j.IndexOf("\"current\"");
                string cur = i >= 0 ? j.Substring(i) : j;
                double t = NumJson(cur, "temperature_2m"); int code = (int)NumJson(cur, "weather_code");
                climaCielo = Cielo(code); codClima = code; climaTemp = Math.Round(t) + "°";
                tClima = ahora;
            }
            catch (Exception ex) { tClima = ahora.AddMinutes(-7); Registro.Error("Clima", ex); }

        if (Activo("CF_Dolar") && (ahora - tDolar).TotalMinutes > 5)
            try
            {
                int tipo = Math.Max(0, Math.Min(2, AppBandeja.LeerInt("CF_DolarTipo", 0)));
                string j = Bajar("https://dolarapi.com/v1/dolares/" + RutasDolar[tipo]);
                dolar = "$" + Num(NumJson(j, "venta"), 0);
                tDolar = ahora;
            }
            catch (Exception ex) { tDolar = ahora.AddMinutes(-3); Registro.Error("Dólar", ex); }

        if (Activo("CF_Accion") && (ahora - tAccion).TotalMinutes > 5)
            try
            {
                string sim = Acciones[Math.Max(0, Math.Min(Acciones.Length - 1, AppBandeja.LeerInt("CF_AccionCual", 0)))];
                string j = Bajar("https://query1.finance.yahoo.com/v8/finance/chart/" + sim + "?range=1d&interval=1d");
                double precio = NumJson(j, "regularMarketPrice"), antes = NumJson(j, "chartPreviousClose");
                double va = (precio - antes) / antes * 100;
                accionPrecio = "$" + Num(precio, 2); accionCambio = Variacion(va); accionSube = va >= 0 ? 1 : 2;
                tAccion = ahora;
            }
            catch (Exception ex) { tAccion = ahora.AddMinutes(-3); Registro.Error("Acción", ex); }

        if (Activo("CF_Btc") && (ahora - tBtc).TotalMinutes > 5)
            try
            {
                string j = Bajar("https://api.exchange.coinbase.com/products/BTC-USD/stats");
                double precio = NumJson(j, "last"), abrio = NumJson(j, "open");
                double vb = abrio > 0 ? (precio - abrio) / abrio * 100 : 0;
                btcPrecio = "$" + Num(precio, 0); btcCambio = abrio > 0 ? Variacion(vb) : null; btcSube = vb >= 0 ? 1 : 2;
                tBtc = ahora;
            }
            catch (Exception ex) { tBtc = ahora.AddMinutes(-3); Registro.Error("Bitcoin", ex); }
    }

    // Al cambiar el tipo de dólar o la acción, se vuelve a buscar enseguida
    public static void Refrescar() { tDolar = tAccion = DateTime.MinValue; dolar = accionPrecio = accionCambio = null; }

    // ================= PC =================
    [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [StructLayout(LayoutKind.Sequential)] class MEMSTAT { public uint Len = 64, Load; public ulong TotPhys, AvailPhys, TotPage, AvailPage, TotVirt, AvailVirt, AvailExt; }
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx([In, Out] MEMSTAT m);
    static long uIdle, uKer, uUser; static int cpu = -1;
    static int LeerCpu()
    {
        long i, k, u;
        if (!GetSystemTimes(out i, out k, out u)) return cpu;
        long di = i - uIdle, dt = (k - uKer) + (u - uUser);
        if (uKer != 0 && dt > 0) cpu = (int)Math.Round(100.0 * (dt - di) / dt);
        uIdle = i; uKer = k; uUser = u;
        return Math.Max(0, Math.Min(100, cpu));
    }
    static int LeerRam() { var m = new MEMSTAT(); return GlobalMemoryStatusEx(m) ? (int)m.Load : -1; }

    static string temp; static DateTime tTemp; static bool sinTemp;
    static void ActualizarTemp()
    {
        if (!Activo("CF_Temp") || sinTemp || (DateTime.Now - tTemp).TotalSeconds < 10) return;
        tTemp = DateTime.Now;
        var partes = new List<string>();
        // Placa de video NVIDIA
        try
        {
            string smi = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvidia-smi.exe");
            if (File.Exists(smi))
            {
                var psi = new System.Diagnostics.ProcessStartInfo(smi, "--query-gpu=temperature.gpu --format=csv,noheader,nounits")
                { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true };
                using (var p = System.Diagnostics.Process.Start(psi))
                {
                    string s = p.StandardOutput.ReadToEnd(); p.WaitForExit(3000);
                    int t; if (int.TryParse(s.Trim().Split('\n')[0].Trim(), out t)) partes.Add(t + "° video");
                }
            }
        }
        catch { }
        // Sensores de la placa (no necesitan permisos de administrador)
        try
        {
            using (var b = new System.Management.ManagementObjectSearcher(@"root\CIMV2", "SELECT HighPrecisionTemperature, Temperature FROM Win32_PerfFormattedData_Counters_ThermalZoneInformation"))
            {
                double max = 0;
                foreach (System.Management.ManagementObject o in b.Get())
                {
                    double k = 0;
                    try { k = Convert.ToDouble(o["HighPrecisionTemperature"]) / 10.0; } catch { }
                    if (k <= 0) try { k = Convert.ToDouble(o["Temperature"]); } catch { }
                    if (k > 200) max = Math.Max(max, k - 273.15);
                }
                if (max > 0) partes.Add(Math.Round(max) + "° placa");
            }
        }
        catch { }
        if (partes.Count == 0) { sinTemp = true; temp = "No disponible"; return; }
        temp = string.Join(" · ", partes.ToArray());
    }

    static string ping; static DateTime tPing; static int pingando;
    static void ActualizarPing()
    {
        if (!Activo("CF_Ping") || (DateTime.Now - tPing).TotalSeconds < 5 || Interlocked.Exchange(ref pingando, 1) == 1) return;
        tPing = DateTime.Now;
        try
        {
            using (var p = new System.Net.NetworkInformation.Ping())
            {
                var r = p.Send("1.1.1.1", 1500);
                ping = r.Status == System.Net.NetworkInformation.IPStatus.Success ? r.RoundtripTime + " ms" : "Sin conexión";
            }
        }
        catch { ping = "Sin conexión"; }
        finally { Interlocked.Exchange(ref pingando, 0); }
    }

    static long bytesAntes; static DateTime tBytes; static string red;
    static void ActualizarRed()
    {
        if (!Activo("CF_Red")) return;
        var ahora = DateTime.Now;
        if ((ahora - tBytes).TotalSeconds < 2) return;
        long total = 0;
        try
        {
            foreach (var n in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                if (n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up
                    && n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
                    total += n.GetIPv4Statistics().BytesReceived;
        }
        catch { return; }
        if (bytesAntes > 0 && tBytes != DateTime.MinValue)
        {
            double porSeg = Math.Max(0, total - bytesAntes) / (ahora - tBytes).TotalSeconds;
            red = porSeg >= 1048576 ? Num(porSeg / 1048576, 1) + " MB/s" : Num(porSeg / 1024, 0) + " KB/s";
        }
        bytesAntes = total; tBytes = ahora;
    }

    // ================= Juego =================
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
    static readonly Dictionary<int, DateTime> vistoDesde = new Dictionary<int, DateTime>();
    static string Cronometro()
    {
        int pid; GetWindowThreadProcessId(GetForegroundWindow(), out pid);
        if (pid == 0) return null;
        DateTime inicio;
        if (!vistoDesde.TryGetValue(pid, out inicio))
        {
            try { using (var p = System.Diagnostics.Process.GetProcessById(pid)) inicio = p.StartTime; }
            catch { inicio = DateTime.Now; }   // algunos juegos no dejan ver cuándo se abrieron: se cuenta desde ahora
            if (vistoDesde.Count > 50) vistoDesde.Clear();
            vistoDesde[pid] = inicio;
        }
        var t = DateTime.Now - inicio;
        return ((int)t.TotalHours) + ":" + t.Minutes.ToString("00") + ":" + t.Seconds.ToString("00");
    }

    // ================= Armar las fichas (cada dato con su ícono, color y textos) =================
    public class Ficha
    {
        public int Grupo;            // 0 básicos, 1 juego, 2 internet, 3 PC
        public string Icono;         // letra de la fuente de íconos
        public string Etiqueta, Valor, Sub;
        public int ColorSub;         // 0 normal, 1 verde (sube), 2 rojo (baja)
        public string IconoExtra, ValorExtra;   // hora + clima: ícono y temperatura a la derecha
        public Color ColorIcono = Color.Empty;  // si tiene, el ícono usa este color (ej. el del rango)
        public string Puntos, Nota;             // Rocket League: "611" y "faltan ~9 para Div. III"
        public int Cambio;                      // lo que sumó o restó la última partida
        public float Avance = -1;               // barrita de avance hacia la división siguiente
    }

    // Íconos (Font Awesome, incluida dentro del programa)
    public const string IcReloj = "\uF017", IcCalendario = "\uF073", IcReloj2 = "\uF252", IcAuris = "\uF025", IcJuego = "\uF11B",
        IcTotal = "\uF1DA", IcCrono = "\uF2F2", IcPausa = "\uF7B6", IcSol = "\uF185", IcNube = "\uF0C2", IcSolNube = "\uF6C4",
        IcLluvia = "\uF73D", IcNieve = "\uF2DC", IcRayo = "\uF0E7", IcNiebla = "\uF75F", IcDolar = "\uF53A", IcAccion = "\uF201",
        IcBtc = "\uE0B4", IcCpu = "\uF2DB", IcRam = "\uF538", IcTemp = "\uF2C9", IcPing = "\uF1EB", IcDescarga = "\uF019", IcNotebook = "\uF109";
    public static string IcBateria(int p) { return p >= 88 ? "\uF240" : p >= 63 ? "\uF241" : p >= 38 ? "\uF242" : p >= 13 ? "\uF243" : "\uF244"; }

    static string IcClima(int c)
    {
        if (c == 0) return IcSol;
        if (c <= 2) return IcSolNube;
        if (c == 3) return IcNube;
        if (c == 45 || c == 48) return IcNiebla;
        if (c >= 71 && c <= 77) return IcNieve;
        if (c >= 95) return IcRayo;
        if (c >= 51) return IcLluvia;
        return IcSolNube;
    }
    static int codClima = -1;
    static string climaTemp, climaCielo, accionPrecio, accionCambio, btcPrecio, btcCambio;
    static int accionSube, btcSube;

    // Lista simple (estilo Lista): etiqueta a la izquierda, valor a la derecha
    public static List<KeyValuePair<string, string>> Filas(List<Dispositivo> datos)
    {
        var l = new List<KeyValuePair<string, string>>();
        foreach (var f in Fichas(datos))
            l.Add(new KeyValuePair<string, string>(f.Etiqueta, f.Valor + (string.IsNullOrEmpty(f.Sub) ? "" : (f.ColorSub != 0 ? "  " : " · ") + f.Sub)));
        return l;
    }

    public static List<Ficha> Fichas(List<Dispositivo> datos)
    {
        var l = new List<Ficha>();
        Action<int, string, string, string, string, int> add = (gr, ic, et, va, su, cs) =>
        { if (!string.IsNullOrEmpty(va)) l.Add(new Ficha { Grupo = gr, Icono = ic, Etiqueta = et, Valor = va, Sub = su, ColorSub = cs }); };
        try
        {
            // Lo que tarda (internet, temperatura, ping) va en segundo plano
            if (Interlocked.Exchange(ref buscando, 1) == 0)
                new Thread(() => { try { ActualizarInternet(); ActualizarTemp(); ActualizarPing(); } catch { } finally { Interlocked.Exchange(ref buscando, 0); } }) { IsBackground = true }.Start();
            ActualizarRed();

            var controles = datos.FindAll(x => x.EsDualSense);
            // La hora lleva el clima al lado (si el clima está prendido, va adentro de la misma tarjeta)
            bool climaEnHora = Activo("CF_Hora") && Activo("CF_Clima");
            if (Activo("CF_Hora"))
            {
                if (climaEnHora) l.Add(new Ficha { Grupo = 0, Icono = IcReloj, Etiqueta = ciudad ?? "Hora", Valor = DateTime.Now.ToString("HH:mm"),
                    Sub = climaTemp != null ? climaTemp + (climaCielo != null ? " · " + climaCielo : "") : "Buscando clima...", IconoExtra = codClima >= 0 ? IcClima(codClima) : IcSolNube, ValorExtra = climaTemp });
                else add(0, IcReloj, "Hora", DateTime.Now.ToString("HH:mm"), null, 0);
            }
            if (Activo("CF_Fecha"))
            {
                string dia = DateTime.Now.ToString("dddd", AR);
                add(0, IcCalendario, char.ToUpper(dia[0]) + dia.Substring(1), DateTime.Now.ToString("dd/MM"), null, 0);
            }
            if (Activo("CF_Restante"))
                foreach (var d in controles)
                    add(0, IcReloj2, "Le queda" + (controles.Count > 1 ? " (" + d.Nombre + ")" : ""),
                        d.Lleno ? "Completa" : d.Cargando ? "Cargando" : string.IsNullOrEmpty(d.Restante) ? "Calculando" : d.Restante.Replace("Quedan ", ""), null, 0);
            if (Activo("CF_Otros"))
                foreach (var d in datos.FindAll(x => !x.EsDualSense && !x.Desconectado)) add(0, IcAuris, d.Nombre, d.Porcentaje + "%", null, 0);

            string nombre, ruta, exe = null;
            bool hayJuego = false; JuegoInfo j = null;
            if (Activo("CF_Juego") || Activo("CF_Crono"))
            {
                exe = Juegos.Adelante(out nombre, out ruta);
                hayJuego = Juegos.EsJuegoPosible(exe);
                if (hayJuego) Juegos.Lista.TryGetValue(exe, out j);
            }
            if (Activo("CF_Juego") && j != null) { string nj = j.Nombre ?? exe; int pa = nj.IndexOf(" ("); if (pa > 0) nj = nj.Substring(0, pa); add(1, IcJuego, nj, Tiempo(j.Hoy), "hoy", 0); }   // sin "(64-bit, DX11...)"
            if (Activo("CF_TotalHoy")) { int t = 0; foreach (var x in Juegos.Lista.Values) t += x.Hoy; add(1, IcTotal, "Jugado hoy", Tiempo(t), "en total", 0); }
            if (Activo("CF_Crono") && hayJuego) add(1, IcCrono, "Partida", Cronometro(), null, 0);
            if (Activo("CF_RL"))
            {
                int m = ModoRL, r = RangoRL(m);
                var fr = new Ficha { Grupo = 1, Icono = IcTrofeo, Etiqueta = "Rango " + ModosRL[m], Valor = RangosRL[r],
                    Sub = r == 0 || r == RangosRL.Length - 1 ? null : DivisionesRL[DivRL(m)], ColorIcono = ColorRango(r) };
                int pts = PuntosRL(m);
                if (pts != int.MinValue)
                {
                    fr.Puntos = pts.ToString(); fr.Cambio = CambioRL(m);
                    int falta; string sig; float av;
                    if (FaltaRL(m, out falta, out sig, out av)) { fr.Nota = falta == 0 ? "a punto de subir a " + sig : "faltan ~" + falta + " para " + sig; fr.Avance = falta == 0 ? 1 : av; }
                }
                l.Add(fr);
            }
            if (Activo("CF_Pausa"))
            {
                if (AppBandeja.MinutosPausa() <= 0) add(1, IcPausa, "Próxima pausa", "Apagada", null, 0);
                else if (AppBandeja.ProximaPausa != DateTime.MinValue) add(1, IcPausa, "Próxima pausa", Tiempo((int)(AppBandeja.ProximaPausa - DateTime.Now).TotalSeconds + 59), "faltan", 0);
                else add(1, IcPausa, "Próxima pausa", "Sin jugar", null, 0);
            }

            if (Activo("CF_Clima") && !climaEnHora) add(2, codClima >= 0 ? IcClima(codClima) : IcSolNube, ciudad ?? "Clima", climaTemp ?? "...", climaCielo, 0);
            if (Activo("CF_Dolar")) add(2, IcDolar, "Dólar " + TiposDolar[Math.Max(0, Math.Min(2, AppBandeja.LeerInt("CF_DolarTipo", 0)))].ToLower(), dolar ?? "...", null, 0);
            if (Activo("CF_Accion")) add(2, IcAccion, Acciones[Math.Max(0, Math.Min(Acciones.Length - 1, AppBandeja.LeerInt("CF_AccionCual", 0)))], accionPrecio ?? "...", accionCambio, accionSube);
            if (Activo("CF_Btc")) add(2, IcBtc, "Bitcoin", btcPrecio ?? "...", btcCambio, btcSube);

            if (Activo("CF_PC"))
            {
                add(3, IcCpu, "CPU", LeerCpu() + "%", null, 0);
                int ram = LeerRam(); if (ram >= 0) add(3, IcRam, "RAM", ram + "%", null, 0);
            }
            if (Activo("CF_Temp")) add(3, IcTemp, "Temperatura", temp ?? "...", null, 0);
            if (Activo("CF_Ping")) add(3, IcPing, "Ping", ping ?? "...", null, 0);
            if (Activo("CF_Red")) add(3, IcDescarga, "Descarga", red ?? "...", null, 0);
            if (Activo("CF_Notebook"))
            {
                var ps = SystemInformation.PowerStatus;
                if ((ps.BatteryChargeStatus & BatteryChargeStatus.NoSystemBattery) == 0 && ps.BatteryLifePercent <= 1)
                    add(3, IcNotebook, "Notebook", Math.Round(ps.BatteryLifePercent * 100) + "%", ps.PowerLineStatus == PowerLineStatus.Online ? "enchufada" : null, 0);
                else add(3, IcNotebook, "Notebook", "Sin batería", null, 0);
            }
        }
        catch (Exception ex) { Registro.Error("Cartel fijo (datos)", ex); }
        return l;
    }

    // Para las fotos de ejemplo
    public static void Ejemplo()
    {
        ciudad = "Buenos Aires"; climaTemp = "28°"; climaCielo = "Despejado"; codClima = 0; dolar = "$1.690";
        accionPrecio = "$587,20"; accionCambio = "▲ 0,8%"; accionSube = 1; btcPrecio = "$98.500"; btcCambio = "▼ 1,2%"; btcSube = 2;
        temp = "48°"; ping = "18 ms"; red = "2,4 MB/s"; tPing = tTemp = tBytes = DateTime.Now.AddHours(1); sinTemp = true;
        tClima = tDolar = tAccion = tBtc = DateTime.Now.AddHours(1);
    }
}
// ---- Ventana principal (dibujada a mano: liviana y con estilo propio) ----
class Interfaz
{
    public List<Dispositivo> Datos = new List<Dispositivo>();
    public int Categoria = Cat.Todos;
    public Point Mouse = new Point(-1, -1);
    public bool Inicio, Aviso, Completo, Prolongado;
    public string ClaveDetalle;                 // control abierto en la pantalla de detalle
    public int RangoHistorial;                  // 0 = 24 horas, 1 = 7 días
    public DualSense.EnVivo Vivo;               // datos en vivo para la prueba del control
    public Action AlCambiarProlongado, AlAbrirPrueba, AlCerrarPrueba;
    public Action<Dispositivo, int> AlElegirColor;
    public Action<Dispositivo> AlCambiarAhorro;
    public Action<string> AlBuscarControl, AlApagarControl, AlCambiarAjuste;   // ajuste: nombre del interruptor guardado
    public Action<int> AlVibrar;                                               // 0 izquierda, 1 derecha
    public Action AlGatillos, AlGuardarCopia, AlRestaurarCopia, AlCambioLuzJuego, AlCambioGatilloJuego;
    public bool GatillosActivos;
    public Func<string, bool> EsBluetooth;
    public Action<bool> AlCambiarBT;                 // encender / apagar el Bluetooth de la PC
    public Action<Dispositivo, int> AlOpcion;        // 0 buscar, 1 apagar, 2 detalles, 3 desconectar, 4 quitar
    public string MenuDe;                            // tarjeta con el menú de opciones abierto
    public bool MenuConfirmar;                       // el menú muestra "¿Quitar...?"
    public bool MenuCargar;                          // el menú muestra las opciones de "Al terminar de cargar"
    static string ClaveMenu(Dispositivo d) { return d.Clave ?? d.Direccion ?? d.Nombre; }
    public int PestanaConfig;                     // 0 General, 1 Avisos, 2 Apariencia, 3 Atajos, 4 Perfiles, 5 Datos
    public int PerfilEditando = -1;
    public DateTime ConfirmarBorrado = DateTime.MinValue; public int PerfilABorrar = -1;
    public Action<int> AlUsarPerfil;
    public Action AlActualizar, AlBuscarActualizacion, AlAbrirAlcance, AlLimpiarBusqueda;
    public string Busqueda = "";
    public string Resaltar; public DateTime ResaltarHasta;
    public Rectangle CajaBusqueda;                // dónde va el cuadro para escribir (lo usa la ventana)

    // Todas las opciones de Configuración: texto exacto de la fila, pestaña y palabras extra para encontrarla
    static readonly string[][] Indice =
    {
        new[] { "Iniciar con Windows", "0", "arranque inicio encender automatico" },
        new[] { "Botón de silencio del control = micrófono de la PC", "0", "mute mic microfono discord silenciar" },
        new[] { "Apagado automático (Bluetooth)", "0", "apagar quieto minutos inactivo" },
        new[] { "Al terminar de cargar (solo la próxima vez)", "0", "suspender apagar pc noche cargado" },
        new[] { "Batería baja (al 20% y al 10%)", "1", "aviso cartel poca bateria" },
        new[] { "Vibrar el control cuando avisa batería baja", "1", "vibracion aviso" },
        new[] { "Recordar cargarlo al abrir un juego (menos de 30%)", "1", "recordatorio juego" },
        new[] { "Carga completa (al llegar al 100%)", "1", "aviso lleno cien" },
        new[] { "Carga prolongada (más de 2 h enchufado al 100%)", "1", "aviso enchufado mucho tiempo" },
        new[] { "Carga lenta (cable o cargador con problemas)", "1", "cable cargador lento" },
        new[] { "Pausa para descansar", "1", "descanso horas jugando tiempo" },
        new[] { "Sonido de los avisos", "1", "sonar ruido audio" },
        new[] { "Widgets sobre el juego", "2", "bateria sobre el juego cartel fijo widgets hora clima dolar accion bitcoin cpu ram ping overlay" },
        new[] { "Atajo Ctrl+Alt+B: mostrar u ocultar", "2", "teclado atajo cartel fijo overlay" },
        new[] { "Estilo", "2", "widgets tarjetas cristal pildoras lista" },
        new[] { "Rango RL: modo", "2", "rocket league rango ranked diamante campeon" },
        new[] { "Leer de la pantalla", "2", "rocket league puntos mmr leer pantalla automatico" },
        new[] { "Tema", "3", "oscuro claro color apariencia playstation" },
        new[] { "Animación de carga", "3", "energia aura liquido combo" },
        new[] { "Modo noche: luz del control tenue", "3", "noche horario brillo luz" },
        new[] { "Colores del ícono", "3", "icono barra amarillo rojo verde porcentaje" },
        new[] { "Create + Options (panel rápido) y Create + △ (widgets)", "4", "panel menu control atajos ps triangulo" },
        new[] { "Activar los demás (volumen, música, captura y perfil)", "4", "volumen musica captura cancion atajos" },
        new[] { "Perfiles", "4", "perfil competitivo combinaciones" },
        new[] { "Copia de seguridad", "5", "backup guardar restaurar datos" },
        new[] { "Actualizaciones", "5", "version nueva actualizar" },
        new[] { "Novedades", "5", "notas version cambios nuevo patch" },
    };
    static readonly string[] NombresPestanas = { "General", "Avisos", "En el juego", "Apariencia", "Control", "Datos" };

    static string SinAcentos(string s)
    {
        var d = (s ?? "").ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        foreach (char c in d) if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark) sb.Append(c);
        return sb.ToString();
    }

    List<string[]> Resultados()
    {
        var r = new List<string[]>();
        var palabras = SinAcentos(Busqueda).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var e in Indice)
        {
            string donde = SinAcentos(e[0] + " " + e[2]);
            bool ok = palabras.Length > 0;
            foreach (var p in palabras) if (!donde.Contains(p)) { ok = false; break; }
            if (ok) r.Add(e);
        }
        return r;
    }

    // Marca con un borde la opción que se buscó (durante 3 segundos)
    void MarcarSi(Graphics g, Rectangle r, string texto)
    {
        if (Resaltar == null || texto != Resaltar || DateTime.Now > ResaltarHasta) return;
        using (var path = Dibujo.Redondeado(Rectangle.Inflate(r, 6, 2), 8))
        using (var p = new Pen(Color.FromArgb(255, 176, 32), 2.5f)) g.DrawPath(p, path);
    }
    public Action<int, Rectangle> AlRenombrar;
    public string EstadoCopia;
    public string JuegoExpandido;                 // juego con la grilla de colores abierta
    public Action<int> AlElegirTema;
    public int Tema;                            // 0 automático, 1 oscuro, 2 claro
    public bool Atajo;
    public Action AlCambiarAtajo;
    public readonly List<KeyValuePair<Rectangle, Action>> Zonas = new List<KeyValuePair<Rectangle, Action>>();
    public Action AlCambiarInicio, AlCambiarAviso, AlCambiar, AlProbar, AlBuscar, AlAbrirBT, AlCambiarCompleto;
    public Action<Encontrado> AlConectar;
    public List<Encontrado> Encontrados = new List<Encontrado>();
    public bool Buscando, BuscoUnaVez;

    public const int AnchoMenu = 210, AltoTarjeta = 84, AltoFila = 68, AltoAnim = 108, AltoAvisos = 176, AltoGeneral = 124, AltoApariencia = 300, AltoJuego = 84, Separacion = 10, Arriba = 76;

    static Color CFondo, CMenu, CTarjeta, CBorde, CSel, CHover, CTexto, CGris, CAzul, CRojo, CVerde, CCaja, CPista,
        CBordeBoton, CBordeHover, CGuia, CAmarillo;
    public static bool Claro;

    // Colores de la ventana según el tema (claro u oscuro)
    public static void AplicarTema(bool claro)
    {
        Claro = claro;
        CAzul = Color.FromArgb(76, 141, 246);
        if (!claro)
        {
            // Estilo PlayStation: azul noche, brillos suaves y detalles en blanco
            CAzul = Color.FromArgb(0, 112, 235);
            CFondo = Color.FromArgb(9, 14, 32); CMenu = Color.FromArgb(7, 11, 26); CTarjeta = Color.FromArgb(19, 29, 58);
            CBorde = Color.FromArgb(36, 52, 94); CSel = Color.FromArgb(30, 47, 92); CHover = Color.FromArgb(25, 38, 76);
            CTexto = Color.FromArgb(246, 248, 255); CGris = Color.FromArgb(148, 162, 196); CCaja = Color.FromArgb(25, 38, 74);
            CPista = Color.FromArgb(38, 54, 98); CBordeBoton = Color.FromArgb(58, 78, 130); CBordeHover = Color.FromArgb(110, 140, 210);
            CGuia = Color.FromArgb(32, 46, 84); CRojo = Color.FromArgb(255, 86, 96); CVerde = Color.FromArgb(52, 210, 120);
            CAmarillo = Color.FromArgb(255, 190, 40);
        }
        else
        {
            CFondo = Color.FromArgb(243, 243, 246); CMenu = Color.FromArgb(233, 233, 238); CTarjeta = Color.FromArgb(255, 255, 255);
            CBorde = Color.FromArgb(218, 218, 226); CSel = Color.FromArgb(224, 230, 242); CHover = Color.FromArgb(226, 226, 232);
            CTexto = Color.FromArgb(24, 24, 30); CGris = Color.FromArgb(96, 96, 108); CCaja = Color.FromArgb(238, 238, 243);
            CPista = Color.FromArgb(214, 214, 222); CBordeBoton = Color.FromArgb(190, 190, 200); CBordeHover = Color.FromArgb(160, 170, 195);
            CGuia = Color.FromArgb(222, 222, 230); CRojo = Color.FromArgb(214, 48, 48); CVerde = Color.FromArgb(30, 150, 60);
            CAmarillo = Color.FromArgb(190, 130, 0);
        }
    }
    static Interfaz() { AplicarTema(false); }

    static readonly string FuenteIconos = ElegirFuenteIconos();
    static Font F(float px, FontStyle s) { return new Font("Segoe UI", px, s, GraphicsUnit.Pixel); }
    static readonly Font FTituloApp = F(14, FontStyle.Bold), FMenu = F(13.5f, FontStyle.Regular),
        FTitulo = F(24, FontStyle.Bold), FNombre = F(14.5f, FontStyle.Bold), FSub = F(12.5f, FontStyle.Regular),
        FPorc = F(16, FontStyle.Bold), FVacio = F(14, FontStyle.Regular), FBoton = F(13.5f, FontStyle.Bold), FNombreGrande = F(16, FontStyle.Bold), FPorcGrande = F(19, FontStyle.Bold), FValor = F(17, FontStyle.Bold);
    static readonly Font FIcoMenu = new Font(FuenteIconos, 13, FontStyle.Regular, GraphicsUnit.Pixel),
        FIcoTarjeta = new Font(FuenteIconos, 18, FontStyle.Regular, GraphicsUnit.Pixel),
        FIcoGrande = new Font(FuenteIconos, 26, FontStyle.Regular, GraphicsUnit.Pixel);

    static string ElegirFuenteIconos()
    {
        foreach (var n in new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" })
            using (var f = new Font(n, 12)) if (f.Name == n) return n;
        return "Segoe UI Symbol";
    }

    static readonly string[] Titulos = { "Dispositivos", "Controles", "Auriculares", "Teclados", "Mouse", "Otros dispositivos", "Configuración", "Agregar dispositivo", "Control", "Prueba del control", "Horas de juego", "Botones más usados", "Estadísticas de carga", "Alcance del Bluetooth", "Widgets sobre el juego" };
    // Íconos de cada sección (dibujos incluidos en el programa)
    static readonly string[] Glifos = { "\uF11B", "\uF11B", "\uF025", "\uF11C", "\uF8CC", "\uF1E6", "\uF013", "\uF067", "\uF11B", "\uF11B", "\uF017", "\uF25A", "\uF0E7", "\uF012", "\uF009" };
    static readonly string[] Tipos = { "Dispositivo", "Control", "Auriculares", "Teclado", "Mouse", "Dispositivo" };

    static int AltoUltimasCargas(int n) { return n == 0 ? 80 : 46 + Math.Min(5, n) * 32 + 8; }
    const int AltoGrupo = 26;
    bool SinTipo;
    static readonly string[] NombresGrupo = { "Otros", "Controles", "Auriculares", "Teclados", "Mouse", "Otros dispositivos" };
    static readonly Font FGrupo = F(11.5f, FontStyle.Bold);
    static bool HayVariosTipos(List<Dispositivo> l) { return l.Select(x => x.Categoria).Distinct().Count() > 1; }

    public List<Dispositivo> Visibles()
    {
        // Ordenados por tipo: primero los controles, después auriculares, teclados...
        if (Categoria == Cat.Todos) return Datos.OrderBy(x => x.Categoria == Cat.Todos ? 9 : x.Categoria).ToList();
        return Datos.FindAll(d => d.Categoria == Categoria);
    }

    public int AltoNecesario()
    {
        if (Categoria == Cat.Config && Busqueda.Length > 0) return Arriba + 56 + Math.Max(1, Math.Min(8, Resultados().Count)) * 46 + 24;
        if (Categoria == Cat.Config)
        {
            int[] altos = { 124 + 10 + 88 + 10 + 88, 64 + 6 * 36 + 10 + 46 + 44, AltoCartelTab, AltoApariencia, AltoAtajos + 10 + AltoPerfiles(), 96 + 10 + 96 + 10 + AltoNovedades() };
            return Arriba + 48 + altos[PestanaConfig] + 24;
        }
        if (Categoria == Cat.Juegos)
        {
            int n = Math.Max(1, Math.Min(5, Juegos.Ordenados().Count));
            return Arriba + 94 + n * (AltoJuego + Separacion) + (JuegoExpandido != null ? 54 : 0) + 24;
        }
        if (Categoria == Cat.Detalle) return Arriba + 94 + 186 + 200 + AltoFila + 24;
        if (Categoria == Cat.Botones) return Arriba + 64 + 10 + 320 + 24;
        if (Categoria == Cat.Cargas) { var dc = DispositivoDetalle(); return Arriba + 94 + 136 + 10 + AltoUltimasCargas(dc == null ? 0 : Cargas.De(dc.Clave).Count) + 24; }
        if (Categoria == Cat.Alcance) return Arriba + 94 + 230 + 10 + 64 + 24;
        if (Categoria == Cat.Prueba) return Arriba + 190 + 10 + 74 + 10 + 120 + 10 + 74 + 24;
        if (Categoria == Cat.Agregar) return Arriba + 96 + 22 + Math.Max(Encontrados.Count, 1) * (AltoFila + Separacion) + 24;
        var vis = Visibles();
        int grupos = Categoria == Cat.Todos && HayVariosTipos(vis) ? vis.Select(x => x.Categoria).Distinct().Count() : 0;
        return Arriba + Math.Max(vis.Count, 1) * (AltoTarjeta + Separacion) + grupos * AltoGrupo + 24;
    }

    public void Pintar(Graphics g, int W, int H)
    {
        Zonas.Clear();
        ZonasAnimadas.Clear();
        if (Categoria == Cat.Cartel) { Categoria = Cat.Config; PestanaConfig = 2; }   // ahora es una pestaña de Configuración
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.Clear(CFondo);
        if (!Claro) FondoPS(g, W, H);

        // --- Menú lateral ---
        using (var b = new SolidBrush(Claro ? CMenu : Color.FromArgb(170, CMenu))) g.FillRectangle(b, 0, 0, AnchoMenu, H);
        using (var p = new Pen(Claro ? CBorde : Color.FromArgb(70, CBorde))) g.DrawLine(p, AnchoMenu, 0, AnchoMenu, H);
        // Marca: ícono del control + nombre
        var marca = new Rectangle(18, 16, 28, 28);
        using (var path = Dibujo.Redondeado(marca, 8)) using (var b = new SolidBrush(CAzul)) g.FillPath(b, path);
        Iconos.Dibujar(g, "\uF11B", 15, Color.White, marca);
        Texto(g, "Batería DualSense", FTituloApp, CTexto, new Rectangle(54, 16, AnchoMenu - 60, 28), false);

        // Menú simple: solo tres secciones
        int y = 70;
        ItemMenu(g, Cat.Todos, y); y += 42;
        ItemMenu(g, Cat.Juegos, y); y += 42;
        ItemMenu(g, Cat.Config, y);

        // --- Contenido ---
        int x0 = AnchoMenu + 28, ancho = W - x0 - 28;
        var det = DispositivoDetalle();
        string titulo = Categoria == Cat.Detalle && det != null ? det.Nombre : Titulos[Categoria];
        Texto(g, titulo, FTitulo, CTexto, new Rectangle(x0, 18, ancho - (Categoria == Cat.Detalle ? 380 : Categoria == Cat.Config ? 260 : Categoria == Cat.Agregar ? 316 : Categoria <= Cat.Otros ? 290 : 220), 38), false);

        if (Categoria == Cat.Config) { PintarConfig(g, x0, ancho); return; }
        if (Categoria == Cat.Detalle) { PintarDetalle(g, x0, ancho, det); return; }
        if (Categoria == Cat.Prueba) { PintarPrueba(g, x0, ancho); return; }
        if (Categoria == Cat.Juegos) { PintarJuegos(g, x0, ancho); return; }
        if (Categoria == Cat.Botones) { PintarBotones(g, x0, ancho, det); return; }
        if (Categoria == Cat.Cargas) { PintarCargas(g, x0, ancho, det); return; }
        if (Categoria == Cat.Alcance) { PintarAlcance(g, x0, ancho, det); return; }
        if (Categoria == Cat.Agregar) { PintarAgregar(g, x0, ancho); return; }

        // Botón de arriba a la derecha, como en la referencia
        Boton(g, new Rectangle(x0 + ancho - 112, 22, 112, 34), "Agregar", "\uF067", false, true,
            () => { Categoria = Cat.Agregar; if (AlCambiar != null) AlCambiar(); });
        PildoraBT(g, new Rectangle(x0 + ancho - 112 - 10 - AnchoPildora, 22, AnchoPildora, 34));

        var lista = Visibles();
        if (lista.Count == 0)
        {
            string msj = Categoria == Cat.Todos
                ? "No hay dispositivos con batería conectados.\nConectá el control por cable USB o Bluetooth."
                : "No hay dispositivos de este tipo conectados.";
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            using (var b = new SolidBrush(CGris))
                g.DrawString(msj, FVacio, b, new RectangleF(x0, Arriba, ancho, 140), sf);
            return;
        }
        y = Arriba;
        Rectangle botonMenu = Rectangle.Empty; Dispositivo dm = null;
        bool agrupar = Categoria == Cat.Todos && HayVariosTipos(lista);
        SinTipo = agrupar;   // el título del grupo ya dice el tipo
        int tipoAnterior = -1;
        foreach (var d in lista)
        {
            if (agrupar && d.Categoria != tipoAnterior)
            {
                // Título de cada grupo: CONTROLES, AURICULARES...
                Texto(g, NombresGrupo[d.Categoria].ToUpper(), FGrupo, CGris, new Rectangle(x0 + 4, y, ancho, AltoGrupo - 6), false);
                y += AltoGrupo;
                tipoAnterior = d.Categoria;
            }
            var rt = new Rectangle(x0, y, ancho, AltoTarjeta);
            Tarjeta(g, d, rt);
            if (MenuDe != null && ClaveMenu(d) == MenuDe) { dm = d; botonMenu = BotonOpciones(rt); }
            y += AltoTarjeta + Separacion;
        }
        if (MenuDe != null && dm == null) { MenuDe = null; MenuConfirmar = false; }   // el dispositivo ya no está
        if (dm != null) MenuOpciones(g, dm, botonMenu, H);
    }

    const int AnchoPildora = 156;

    static Rectangle BotonOpciones(Rectangle tarjeta) { return new Rectangle(tarjeta.Right - 14 - 34, tarjeta.Y + (tarjeta.Height - 34) / 2, 34, 34); }

    // Bluetooth de la PC: estado + interruptor, arriba a la derecha
    void PildoraBT(Graphics g, Rectangle r)
    {
        int est = RadioBT.Estado; bool cambiando = RadioBT.Cambiando;
        bool usable = est >= 0 && !cambiando;
        bool hover = usable && r.Contains(Mouse);
        using (var path = Dibujo.Redondeado(r, Redondez(r)))
        {
            using (var b = new SolidBrush(hover ? CSel : CTarjeta)) g.FillPath(b, path);
            using (var p = new Pen(CBordeBoton)) g.DrawPath(p, path);
        }
        bool on = est == 1;
        Color col = on ? CAzul : CGris;
        Iconos.Dibujar(g, "\uF294", 15, col, new RectangleF(r.X + 9, r.Y, 18, r.Height));
        string txt = est == -1 ? "Sin Bluetooth" : est == -2 ? "Bluetooth" : cambiando ? (on ? "Encendiendo..." : "Apagando...") : on ? "Encendido" : "Apagado";
        Texto(g, txt, FMenu, est < 0 ? CGris : CTexto, new Rectangle(r.X + 32, r.Y, r.Width - 32 - 52, r.Height), false);
        if (est != -1)
        {
            var sw = new RectangleF(r.Right - 10 - 40, r.Y + (r.Height - 22) / 2f, 40, 22);
            if (usable) Interruptor(g, sw, on);
            else using (var path = Dibujo.Redondeado(sw, 11)) using (var p = new Pen(Color.FromArgb(90, CGris), 1.5f)) g.DrawPath(p, path);
        }
        if (usable) Zonas.Add(new KeyValuePair<Rectangle, Action>(r, () => { if (AlCambiarBT != null) AlCambiarBT(!on); }));
    }

    // Menú de opciones de una tarjeta (dibujado por la app, sin carteles de Windows)
    void MenuOpciones(Graphics g, Dispositivo d, Rectangle boton, int H)
    {
        var items = new List<KeyValuePair<string, int>>();   // texto, opción (-1 separador)
        bool bt = d.EsDualSense ? (EsBluetooth != null && EsBluetooth(d.Clave)) : true;
        bool tieneDir = RadioBT.EsDireccion(d.Direccion);
        if (d.Desconectado) items.Add(new KeyValuePair<string, int>("Quitar de la lista", 5));
        else if (d.EsDualSense)
        {
            items.Add(new KeyValuePair<string, int>("Encontrar el control", 0));
            items.Add(new KeyValuePair<string, int>(bt ? "Apagar el control" : "Apagar (solo por Bluetooth)", bt ? 1 : 101));
            items.Add(new KeyValuePair<string, int>("Ver detalles", 2));
            items.Add(new KeyValuePair<string, int>("", -1));
            items.Add(new KeyValuePair<string, int>("Al terminar de cargar", 6));
        }
        else items.Add(new KeyValuePair<string, int>("Desconectar", tieneDir ? 3 : 103));
        if (tieneDir) { items.Add(new KeyValuePair<string, int>("", -1)); items.Add(new KeyValuePair<string, int>("Quitar de Bluetooth", 4)); }

        const int anchoM = 300, altoItem = 36;
        string[] opsCargar = AppBandeja.OpcionesAlCargar;
        int alto = MenuConfirmar ? 132 : MenuCargar ? 12 + 30 + opsCargar.Length * altoItem + 9 + altoItem : 12 + items.Sum(it => it.Value == -1 ? 9 : altoItem);
        int x = boton.Right - anchoM, y = boton.Bottom + 6;
        if (y + alto > H - 8) y = Math.Max(8, boton.Y - 6 - alto);
        var rm = new Rectangle(x, y, anchoM, alto);

        // Sombra y fondo
        using (var path = Dibujo.Redondeado(new Rectangle(rm.X + 2, rm.Y + 4, rm.Width, rm.Height), 10))
        using (var b = new SolidBrush(Color.FromArgb(Claro ? 40 : 90, 0, 0, 0))) g.FillPath(b, path);
        using (var path = Dibujo.Redondeado(rm, 10))
        {
            using (var b = new SolidBrush(CTarjeta)) g.FillPath(b, path);
            using (var p = new Pen(CBordeHover)) g.DrawPath(p, path);
        }

        var nuevas = new List<KeyValuePair<Rectangle, Action>>();
        if (MenuCargar)
        {
            // Submenú: qué hacer cuando termine de cargar (una sola vez)
            Texto(g, "Al terminar de cargar", FBoton, CTexto, new Rectangle(rm.X + 16, rm.Y + 8, rm.Width - 32, 28), false);
            int actual = Math.Max(0, Math.Min(opsCargar.Length - 1, AppBandeja.LeerInt("AlCargar", 0)));
            bool porBt = EsBluetooth != null && EsBluetooth(d.Clave);
            int yy = rm.Y + 38;
            string[] glifos = { "\uF00D", "\uF186", "\uF011", "\uF011" };
            for (int i = 0; i < opsCargar.Length; i++)
            {
                var ri = new Rectangle(rm.X + 6, yy, rm.Width - 12, altoItem);
                bool activo = i != 3 || porBt, hov = activo && ri.Contains(Mouse), elegido = i == actual;
                if (hov) using (var path = Dibujo.Redondeado(ri, 6)) using (var b = new SolidBrush(CHover)) g.FillPath(b, path);
                Color c = !activo ? CGris : CTexto;
                Iconos.Dibujar(g, glifos[i], 13, i == 3 ? (activo ? CAzul : CGris) : c, new RectangleF(ri.X + 10, ri.Y, 20, ri.Height));
                Texto(g, i == 3 && !activo ? "Apagar control (Bluetooth)" : opsCargar[i], FMenu, c, new Rectangle(ri.X + 40, ri.Y, ri.Width - 70, ri.Height), false);
                if (elegido) Iconos.Dibujar(g, "\uF00C", 12, CVerde, new RectangleF(ri.Right - 28, ri.Y, 20, ri.Height));
                if (activo)
                {
                    int op = i;
                    nuevas.Add(new KeyValuePair<Rectangle, Action>(ri, () => { AppBandeja.GuardarInt("AlCargar", op); MenuCargar = false; MenuDe = null; if (AlCambiar != null) AlCambiar(); }));
                }
                yy += altoItem;
            }
            using (var p = new Pen(CBorde)) g.DrawLine(p, rm.X + 12, yy + 4, rm.Right - 12, yy + 4);
            yy += 9;
            var rv = new Rectangle(rm.X + 6, yy, rm.Width - 12, altoItem);
            if (rv.Contains(Mouse)) using (var path = Dibujo.Redondeado(rv, 6)) using (var b = new SolidBrush(CHover)) g.FillPath(b, path);
            Iconos.Dibujar(g, "\uF060", 13, CGris, new RectangleF(rv.X + 10, rv.Y, 20, rv.Height));
            Texto(g, "Volver", FMenu, CGris, new Rectangle(rv.X + 40, rv.Y, rv.Width - 46, rv.Height), false);
            nuevas.Add(new KeyValuePair<Rectangle, Action>(rv, () => { MenuCargar = false; if (AlCambiar != null) AlCambiar(); }));
        }
        else if (MenuConfirmar)
        {
            Texto(g, "¿Quitar " + d.Nombre + "?", FNombre, CTexto, new Rectangle(rm.X + 16, rm.Y + 12, rm.Width - 32, 22), false);
            using (var b = new SolidBrush(CGris))
                g.DrawString("Para volver a usarlo por Bluetooth vas a tener que vincularlo de nuevo.", FSub, b, new RectangleF(rm.X + 16, rm.Y + 38, rm.Width - 32, 40));
            var bc = new Rectangle(rm.X + 16, rm.Bottom - 46, (rm.Width - 40) / 2, 32);
            var bq = new Rectangle(bc.Right + 8, bc.Y, bc.Width, 32);
            int antes = Zonas.Count;
            Boton(g, bc, "Cancelar", false, true, () => { MenuConfirmar = false; if (AlCambiar != null) AlCambiar(); });
            bool hq = bq.Contains(Mouse);
            using (var path = Dibujo.Redondeado(bq, Redondez(bq))) using (var b = new SolidBrush(hq ? Color.FromArgb(255, 110, 110) : CRojo)) g.FillPath(b, path);
            Texto(g, "Quitar", FBoton, Color.White, bq, true);
            var dq = d;
            Zonas.RemoveRange(antes, Zonas.Count - antes);
            nuevas.Add(new KeyValuePair<Rectangle, Action>(bc, () => { MenuConfirmar = false; if (AlCambiar != null) AlCambiar(); }));
            nuevas.Add(new KeyValuePair<Rectangle, Action>(bq, () => { MenuDe = null; MenuConfirmar = false; if (AlOpcion != null) AlOpcion(dq, 4); }));
        }
        else
        {
            int yy = rm.Y + 6;
            foreach (var it in items)
            {
                if (it.Value == -1)
                {
                    using (var p = new Pen(CBorde)) g.DrawLine(p, rm.X + 12, yy + 4, rm.Right - 12, yy + 4);
                    yy += 9; continue;
                }
                var ri = new Rectangle(rm.X + 6, yy, rm.Width - 12, altoItem);
                bool activo = it.Value < 100, hov = activo && ri.Contains(Mouse);
                if (hov) using (var path = Dibujo.Redondeado(ri, 6)) using (var b = new SolidBrush(CHover)) g.FillPath(b, path);
                if (it.Value == 6)
                {
                    int ac = Math.Max(0, Math.Min(3, AppBandeja.LeerInt("AlCargar", 0)));
                    string[] corto = { "Nada", "Suspender", "Apagar PC", "Apagar" };
                    string v = corto[ac] + "  ›"; int wv = (int)Math.Ceiling(g.MeasureString(v, FSub).Width) + 4;   // a la derecha
                    Texto(g, v, FSub, ac == 0 ? CGris : CAzul, new Rectangle(ri.Right - 8 - wv, ri.Y, wv, ri.Height), false);
                }
                string glifo = it.Value == 6 ? "\uF0E7" : it.Value == 0 ? "\uF601" : it.Value == 1 || it.Value == 101 ? "\uF011" : it.Value == 2 ? "\uF05A" : it.Value == 4 ? "\uF1F8" : it.Value == 5 ? "\uF00D" : "\uF127";
                Color c = !activo ? CGris : it.Value == 4 ? CRojo : CTexto;
                Iconos.Dibujar(g, glifo, 14, c, new RectangleF(ri.X + 10, ri.Y, 20, ri.Height));
                Texto(g, it.Key, FMenu, c, new Rectangle(ri.X + 40, ri.Y, ri.Width - 46 - (it.Value == 6 ? 90 : 0), ri.Height), false);
                if (activo)
                {
                    int op = it.Value; var dd = d;
                    nuevas.Add(new KeyValuePair<Rectangle, Action>(ri, () =>
                    {
                        if (op == 4) { MenuConfirmar = true; if (AlCambiar != null) AlCambiar(); return; }
                        if (op == 6) { MenuCargar = true; if (AlCambiar != null) AlCambiar(); return; }
                        MenuDe = null;
                        if (AlOpcion != null) AlOpcion(dd, op);
                        if (AlCambiar != null) AlCambiar();
                    }));
                }
                yy += altoItem;
            }
        }
        // Con el menú abierto: sus opciones primero; un clic en cualquier otro lado solo lo cierra
        nuevas.Add(new KeyValuePair<Rectangle, Action>(rm, null));
        nuevas.Add(new KeyValuePair<Rectangle, Action>(new Rectangle(0, 0, 10000, 10000), () => { MenuDe = null; MenuConfirmar = false; MenuCargar = false; if (AlCambiar != null) AlCambiar(); }));
        Zonas.InsertRange(0, nuevas);
    }

    void ItemMenu(Graphics g, int c, int y)
    {
        var r = new Rectangle(12, y, AnchoMenu - 24, 36);
        bool sel = Categoria == c || (c == Cat.Config && Categoria == Cat.Cartel)
            || (c == Cat.Todos && (Categoria <= Cat.Otros || Categoria == Cat.Agregar || Categoria == Cat.Detalle || Categoria == Cat.Prueba || Categoria == Cat.Botones || Categoria == Cat.Cargas || Categoria == Cat.Alcance));
        bool hover = r.Contains(Mouse);
        Color col;
        if (!Claro && sel)
        {
            // Estilo PlayStation: la sección elegida se ve blanca
            using (var path = Dibujo.Redondeado(r, 18)) using (var b = new SolidBrush(Color.FromArgb(245, 248, 255))) g.FillPath(b, path);
            col = Color.FromArgb(10, 16, 36);
        }
        else
        {
            if (sel || hover)
                using (var path = Dibujo.Redondeado(r, Claro ? 6 : 18))
                using (var b = new SolidBrush(sel ? CSel : CHover)) g.FillPath(b, path);
            if (sel && Claro) using (var path = Dibujo.Redondeado(new RectangleF(r.X, r.Y + 10, 3, 16), 1.5f)) using (var b = new SolidBrush(CAzul)) g.FillPath(b, path);
            col = sel || hover ? CTexto : CGris;
        }
        Iconos.Dibujar(g, Glifos[c], 15, col, new RectangleF(r.X + 12, r.Y, 20, r.Height));
        Texto(g, Titulos[c], sel ? FBoton : FMenu, col, new Rectangle(r.X + 42, r.Y, r.Width - 46, r.Height), false);
        int cc = c;
        Zonas.Add(new KeyValuePair<Rectangle, Action>(r, () => { Categoria = cc; if (AlCambiar != null) AlCambiar(); }));
    }

    // ---- Animaciones de carga ----
    public int Animacion = 4;          // 0 ninguna, 1 energía, 2 aura, 3 líquido, 4 combo
    public float Tiempo;               // segundos, lo avanza la ventana
    public readonly List<Rectangle> ZonasAnimadas = new List<Rectangle>();
    static readonly string[] NombresAnim = { "Ninguna", "Energía", "Aura", "Líquido", "Combo" };
    public Action<int> AlElegirAnimacion;

    public bool HayAnimacion()
    {
        if (Animacion == 0 || Categoria > Cat.Otros) return false;
        return Visibles().Exists(d => d.Cargando && !d.Lleno);
    }

    bool Usa(int efecto) { return Animacion == efecto || Animacion == 4; }

    void Tarjeta(Graphics g, Dispositivo d, Rectangle r)
    {
        bool fantasma = d.Desconectado;
        bool anima = !fantasma && Animacion != 0 && d.Cargando && !d.Lleno;
        if (anima) ZonasAnimadas.Add(Rectangle.Inflate(r, 8, 8));
        bool clic = d.EsDualSense, hover = clic && r.Contains(Mouse);
        if (clic)
        {
            var dd = d;
            Zonas.Add(new KeyValuePair<Rectangle, Action>(r, () => { ClaveDetalle = dd.Clave; Categoria = Cat.Detalle; if (AlCambiar != null) AlCambiar(); }));
        }

        Superficie(g, r, 14, hover);
        using (var path = Dibujo.Redondeado(r, 14))
        {
            if (anima && Usa(3)) Liquido(g, path, r, d.Porcentaje);
            if (anima && Usa(2)) Aura(g, path, r);
        }

        // Ícono (grande); el DualSense con su dibujo propio o la foto del usuario
        int lado = AltoTarjeta - 24;
        var caja = new Rectangle(r.X + 14, r.Y + (r.Height - lado) / 2, lado, lado);
        Image img = d.Nombre.StartsWith("DualSense") ? ImagenControl.Obtener() : null;
        using (var path = Dibujo.Redondeado(caja, 10))
        {
            if (img != null && ImagenControl.EsFoto && !fantasma)
            {
                // Fondo claro para que se vea bien un control oscuro
                using (var lg = new LinearGradientBrush(caja, Color.FromArgb(222, 225, 232), Color.FromArgb(168, 173, 184), 90f)) g.FillPath(lg, path);
            }
            else using (var b = new SolidBrush(CCaja)) g.FillPath(b, path);
        }
        if (img != null)
        {
            var dst = Rectangle.Inflate(caja, -5, -5);
            float esc = Math.Min(dst.Width / (float)img.Width, dst.Height / (float)img.Height);
            float w = img.Width * esc, h = img.Height * esc;
            var im = g.InterpolationMode; g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            if (fantasma)
            {
                // En gris y medio transparente
                var cm = new System.Drawing.Imaging.ColorMatrix(new[] {
                    new[] { .3f, .3f, .3f, 0, 0 }, new[] { .59f, .59f, .59f, 0, 0 }, new[] { .11f, .11f, .11f, 0, 0 },
                    new[] { 0, 0, 0, .45f, 0 }, new[] { 0, 0, 0, 0, 1f } });
                using (var ia = new System.Drawing.Imaging.ImageAttributes())
                {
                    ia.SetColorMatrix(cm);
                    g.DrawImage(img, new Rectangle((int)(dst.X + (dst.Width - w) / 2), (int)(dst.Y + (dst.Height - h) / 2), (int)w, (int)h), 0, 0, img.Width, img.Height, GraphicsUnit.Pixel, ia);
                }
            }
            else g.DrawImage(img, dst.X + (dst.Width - w) / 2, dst.Y + (dst.Height - h) / 2, w, h);
            g.InterpolationMode = im;
        }
        else Iconos.Dibujar(g, Glifos[d.Categoria], 26, fantasma ? CGris : CTexto, caja);

        // Botón de opciones (⋯) a la derecha de todo
        var bo = BotonOpciones(r);
        bool abierto = MenuDe == ClaveMenu(d), sobreBo = bo.Contains(Mouse);
        using (var path = Dibujo.Redondeado(bo, 8))
        {
            if (abierto || sobreBo) using (var b = new SolidBrush(abierto ? CSel : CHover)) g.FillPath(b, path);
            using (var p = new Pen(abierto || sobreBo ? CBordeHover : CBorde)) g.DrawPath(p, path);
        }
        Iconos.Dibujar(g, "\uF142", 15, CTexto, bo);
        var dmn = d;
        Zonas.Insert(0, new KeyValuePair<Rectangle, Action>(bo, () =>
        {
            string k = ClaveMenu(dmn);
            MenuDe = MenuDe == k ? null : k; MenuConfirmar = false; MenuCargar = false;
            if (AlCambiar != null) AlCambiar();
        }));

        // Columna derecha: porcentaje y barra
        const int anchoBarra = 180;
        int xb = bo.X - 18 - anchoBarra;
        bool baja = !fantasma && !d.Cargando && !d.Lleno && d.Porcentaje < 20;
        Color colPorc = fantasma ? CGris : baja ? CRojo : CTexto;
        Color colBarra = fantasma ? Color.FromArgb(120, CGris) : baja ? CRojo : (d.Cargando || d.Lleno) ? CVerde : CAzul;
        string txtPorc = d.Porcentaje + "%";
        var rPorc = new RectangleF(xb, r.Y + 13, anchoBarra, 26);
        using (var sf = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center })
        using (var b = new SolidBrush(colPorc))
            g.DrawString(txtPorc, FPorcGrande, b, rPorc, sf);
        if (anima && Usa(2))
        {
            float anchoTxt = g.MeasureString(txtPorc, FPorcGrande).Width;
            Rayo(g, rPorc.Right - anchoTxt - 14, rPorc.Y + rPorc.Height / 2);
        }
        var pista = new RectangleF(xb, r.Y + 50, anchoBarra, 6);
        using (var path = Dibujo.Redondeado(pista, 3)) using (var b = new SolidBrush(CPista)) g.FillPath(b, path);
        float lleno = Math.Max(6, anchoBarra * Math.Min(100, d.Porcentaje) / 100f);
        var rLleno = new RectangleF(xb, pista.Y, lleno, pista.Height);
        using (var path = Dibujo.Redondeado(rLleno, 3))
        {
            using (var b = new SolidBrush(colBarra)) g.FillPath(b, path);
            if (anima && Usa(1)) Energia(g, path, rLleno);
        }

        string bajo = fantasma ? "Última vez " + Conocidos.Hace(d.Visto) : d.Restante;
        if (!string.IsNullOrEmpty(bajo))
            Texto(g, bajo, FSub, CGris, new Rectangle(xb, r.Y + 61, anchoBarra, 18), false);

        // Nombre y detalle
        int xt = caja.Right + 16, anchoTexto = xb - xt - 30;
        string sub = (SinTipo ? "" : Tipos[d.Categoria] + " · ") + d.Conexion + (d.Lleno ? " · Completa" : d.Cargando ? " · Cargando" : "");
        Texto(g, d.Nombre, FNombreGrande, fantasma ? CGris : CTexto, new Rectangle(xt, r.Y + 17, anchoTexto, 24), false);
        Texto(g, sub, FSub, d.Cargando || d.Lleno ? CVerde : CGris, new Rectangle(xt, r.Y + 44, anchoTexto, 20), false);
    }

    // 1) Energía: un brillo recorre la barra y salen chispas de la punta
    void Energia(Graphics g, GraphicsPath barra, RectangleF r)
    {
        float ciclo = (Tiempo % 1.6f) / 1.6f;
        float cx = r.X - 40 + (r.Width + 80) * ciclo;
        var estado = g.Save();
        g.SetClip(barra);
        using (var lg = new LinearGradientBrush(new RectangleF(cx - 40, r.Y, 80, r.Height), Color.FromArgb(0, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 0f))
        {
            var cb = new ColorBlend { Positions = new[] { 0f, 0.5f, 1f }, Colors = new[] { Color.FromArgb(0, 255, 255, 255), Color.FromArgb(200, 230, 255, 235), Color.FromArgb(0, 255, 255, 255) } };
            lg.InterpolationColors = cb;
            g.FillRectangle(lg, cx - 40, r.Y, 80, r.Height);
        }
        g.Restore(estado);

        // Chispas
        float px = r.Right, py = r.Y + r.Height / 2;
        for (int i = 0; i < 9; i++)
        {
            float f = (Tiempo * 1.3f + i / 9f) % 1f;
            double ang = (-70 + (i * 37) % 140) * Math.PI / 180.0;
            float dist = 4 + f * 22;
            float x = px + (float)Math.Cos(ang) * dist * 0.8f;
            float y = py + (float)Math.Sin(ang) * dist;
            int a = (int)(230 * (1 - f));
            float s = 2.6f * (1 - f) + 0.8f;
            using (var b = new SolidBrush(Color.FromArgb(a, i % 3 == 0 ? Color.FromArgb(255, 255, 200) : Color.FromArgb(120, 255, 160))))
                g.FillEllipse(b, x - s / 2, y - s / 2, s, s);
        }
        // Resplandor en la punta
        float brillo = 0.6f + 0.4f * (float)Math.Sin(Tiempo * 8);
        using (var b = new SolidBrush(Color.FromArgb((int)(90 * brillo), 140, 255, 170))) g.FillEllipse(b, px - 7, py - 7, 14, 14);
    }

    // 2) Aura: borde con degradé que gira y resplandor suave
    void Aura(Graphics g, GraphicsPath tarjeta, Rectangle r)
    {
        float ang = (Tiempo * 140) % 360;
        double rad = ang * Math.PI / 180;
        float cx = r.X + r.Width / 2f, cy = r.Y + r.Height / 2f, rr = r.Width / 2f;
        var p1 = new PointF(cx - (float)Math.Cos(rad) * rr, cy - (float)Math.Sin(rad) * rr);
        var p2 = new PointF(cx + (float)Math.Cos(rad) * rr, cy + (float)Math.Sin(rad) * rr);
        if (Math.Abs(p1.X - p2.X) < 1 && Math.Abs(p1.Y - p2.Y) < 1) p2.X += 1;
        using (var lg = new LinearGradientBrush(p1, p2, Color.White, Color.White))
        {
            lg.InterpolationColors = new ColorBlend
            {
                Positions = new[] { 0f, 0.35f, 0.5f, 0.65f, 1f },
                Colors = new[] { Color.FromArgb(40, 200, 90), Color.FromArgb(70, 230, 255), Color.FromArgb(235, 255, 245),
                                 Color.FromArgb(70, 230, 255), Color.FromArgb(40, 200, 90) }
            };
            lg.WrapMode = WrapMode.TileFlipX;
            float pulso = 0.5f + 0.5f * (float)Math.Sin(Tiempo * 3);
            using (var glow = new Pen(Color.FromArgb((int)(25 + 35 * pulso), 80, 255, 160), 7f)) g.DrawPath(glow, tarjeta);
            using (var glow2 = new Pen(Color.FromArgb((int)(40 + 40 * pulso), 80, 255, 180), 3.5f)) g.DrawPath(glow2, tarjeta);
            using (var p = new Pen(lg, 1.8f)) g.DrawPath(p, tarjeta);
        }
    }

    // Rayo fijo junto al porcentaje
    void Rayo(Graphics g, float x, float y)
    {
        var pts = new[] { new PointF(2, -9), new PointF(-5, 1), new PointF(0, 1), new PointF(-2, 9), new PointF(5, -2), new PointF(0, -2) };
        for (int i = 0; i < pts.Length; i++) pts[i] = new PointF(x + pts[i].X, y + pts[i].Y);
        using (var b = new SolidBrush(Color.FromArgb(255, 255, 214, 60))) g.FillPolygon(b, pts);
    }

    // 3) Líquido: la tarjeta se llena de líquido verde con olas y burbujas
    void Liquido(Graphics g, GraphicsPath tarjeta, Rectangle r, int porcentaje)
    {
        float nivel = r.X + r.Width * Math.Max(4, Math.Min(100, porcentaje)) / 100f;
        var estado = g.Save();
        g.SetClip(tarjeta);
        using (var ola = new GraphicsPath())
        {
            var pts = new List<PointF> { new PointF(r.X, r.Y) };
            for (float y = r.Y; y <= r.Bottom; y += 3)
                pts.Add(new PointF(nivel + 5 * (float)Math.Sin(y * 0.16 + Tiempo * 4.5) + 3 * (float)Math.Sin(y * 0.31 - Tiempo * 3), y));
            pts.Add(new PointF(nivel, r.Bottom)); pts.Add(new PointF(r.X, r.Bottom));
            ola.AddPolygon(pts.ToArray());
            using (var lg = new LinearGradientBrush(new RectangleF(r.X, r.Y, Math.Max(2, nivel - r.X + 10), r.Height), Color.FromArgb(18, 60, 190, 100), Color.FromArgb(70, 60, 220, 120), 0f))
                g.FillPath(lg, ola);
            using (var p = new Pen(Color.FromArgb(110, 120, 255, 170), 1.5f))
                g.DrawLines(p, pts.GetRange(1, pts.Count - 3).ToArray());
        }
        // Burbujas que suben
        for (int i = 0; i < 7; i++)
        {
            float f = (Tiempo * (0.35f + (i % 4) * 0.08f) + i * 0.137f) % 1f;
            float bx = r.X + 8 + ((i * 53) % 97) / 97f * Math.Max(10, nivel - r.X - 16);
            float by = r.Bottom - 4 - f * (r.Height - 6);
            float s = 2.5f + (i % 3) * 1.3f;
            using (var p = new Pen(Color.FromArgb((int)(75 * (1 - f * 0.7f)), 170, 255, 200), 1f)) g.DrawEllipse(p, bx - s, by - s, s * 2, s * 2);
        }
        g.Restore(estado);
    }

    // Fila de Configuración para elegir la animación (botones propios, sin listas desplegables)
    void FilaAnimacion(Graphics g, Rectangle r)
    {
        using (var path = Dibujo.Redondeado(r, 8))
        {
            using (var b = new SolidBrush(CTarjeta)) g.FillPath(b, path);
            using (var p = new Pen(CBorde)) g.DrawPath(p, path);
        }
        Texto(g, "Animación de carga", FNombre, CTexto, new Rectangle(r.X + 20, r.Y + 13, r.Width - 40, 22), false);
        Texto(g, "Se ve en la ventana y en el ícono de la barra mientras el control carga.", FSub, CGris, new Rectangle(r.X + 20, r.Y + 36, r.Width - 40, 20), false);
        int n = NombresAnim.Length, gap = 8, x = r.X + 20, ancho = (r.Width - 40 - gap * (n - 1)) / n;
        for (int i = 0; i < n; i++)
        {
            var bt = new Rectangle(x + i * (ancho + gap), r.Y + 64, ancho, 32);
            bool sel = Animacion == i, hover = bt.Contains(Mouse);
            using (var path = Dibujo.Redondeado(bt, Redondez(bt)))
            {
                using (var b = new SolidBrush(sel ? CAzul : hover ? CSel : CCaja)) g.FillPath(b, path);
                if (!sel) using (var p = new Pen(CBordeBoton)) g.DrawPath(p, path);
            }
            Texto(g, NombresAnim[i], FBoton, sel ? Color.White : CTexto, bt, true);
            int ii = i;
            Zonas.Add(new KeyValuePair<Rectangle, Action>(bt, () => { if (AlElegirAnimacion != null) AlElegirAnimacion(ii); }));
        }
    }

    void PintarConfig(Graphics g, int x0, int ancho)
    {
        // Cuadro de búsqueda arriba a la derecha (el texto lo escribe un recuadro real encima)
        CajaBusqueda = new Rectangle(x0 + ancho - 250, 22, 250, 34);
        using (var path = Dibujo.Redondeado(CajaBusqueda, 8))
        {
            using (var b = new SolidBrush(CTarjeta)) g.FillPath(b, path);
            using (var p = new Pen(Busqueda.Length > 0 ? CAzul : CBordeBoton)) g.DrawPath(p, path);
        }
        Iconos.Dibujar(g, "\uF002", 13, CGris, new RectangleF(CajaBusqueda.X + 10, CajaBusqueda.Y, 20, CajaBusqueda.Height));
        if (Busqueda.Length > 0)
        {
            PintarResultados(g, x0, ancho);
            return;
        }
        // Pestañas
        string[] pest = NombresPestanas;
        int gapP = 6, wP = (ancho - gapP * 5) / 6;
        for (int i = 0; i < 6; i++)
        {
            var bt = new Rectangle(x0 + i * (wP + gapP), Arriba, wP, 34);
            bool sel = PestanaConfig == i;
            using (var path = Dibujo.Redondeado(bt, Claro ? 7 : bt.Height / 2f))
            {
                // Estilo PlayStation: la pestaña elegida es blanca
                Color fondo = sel ? (Claro ? CAzul : Color.FromArgb(245, 248, 255)) : bt.Contains(Mouse) ? CSel : (Claro ? CTarjeta : Color.FromArgb(20, 31, 62));
                using (var b = new SolidBrush(fondo)) g.FillPath(b, path);
                if (!sel) using (var p = new Pen(CBorde)) g.DrawPath(p, path);
            }
            Texto(g, pest[i], FBoton, sel ? (Claro ? Color.White : Color.FromArgb(10, 16, 36)) : CTexto, bt, true);
            int ii = i;
            Zonas.Add(new KeyValuePair<Rectangle, Action>(bt, () => { PestanaConfig = ii; if (AlCambiar != null) AlCambiar(); }));
        }
        int y = Arriba + 48;

        if (PestanaConfig == 0)
        {
            var rgen = new Rectangle(x0, y, ancho, 124);
            Panel(g, rgen);
            Texto(g, "General", FNombre, CTexto, new Rectangle(rgen.X + 20, rgen.Y + 14, 200, 22), false);
            LineaInterruptor(g, new Rectangle(rgen.X + 20, rgen.Y + 44, rgen.Width - 40, 36), "Iniciar con Windows", Inicio, AlCambiarInicio);
            LineaAjuste(g, new Rectangle(rgen.X + 20, rgen.Y + 80, rgen.Width - 40, 36), "Botón de silencio del control = micrófono de la PC", "Microfono", 0);
            y += 134;

            var rap = new Rectangle(x0, y, ancho, 88);
            Panel(g, rap);
            Texto(g, "Apagado automático (Bluetooth)", FNombre, CTexto, new Rectangle(rap.X + 20, rap.Y + 12, 300, 22), false);
            MarcarSi(g, Rectangle.Inflate(rap, -6, -2), "Apagado automático (Bluetooth)");
            int[] mins = { 0, 10, 20, 30 };
            int actual = Array.IndexOf(mins, AppBandeja.LeerInt("ApagadoAuto", 0));
            FilaChips(g, new Rectangle(rap.X + 20, rap.Y + 44, rap.Width - 40, 32), "Si queda quieto", new[] { "Nunca", "10 min", "20 min", "30 min" }, Math.Max(0, actual),
                i => { AppBandeja.GuardarInt("ApagadoAuto", mins[i]); if (AlCambiar != null) AlCambiar(); });
            y += 98;

            var rcg = new Rectangle(x0, y, ancho, 88);
            Panel(g, rcg);
            Texto(g, "Al terminar de cargar (solo la próxima vez)", FNombre, CTexto, new Rectangle(rcg.X + 20, rcg.Y + 12, 400, 22), false);
            MarcarSi(g, Rectangle.Inflate(rcg, -6, -2), "Al terminar de cargar (solo la próxima vez)");
            FilaChips(g, new Rectangle(rcg.X + 20, rcg.Y + 44, rcg.Width - 40, 32), "", new[] { "No hacer nada", "Suspender la PC", "Apagar la PC", "Apagar el control" },
                Math.Max(0, Math.Min(3, AppBandeja.LeerInt("AlCargar", 0))), op => { AppBandeja.GuardarInt("AlCargar", op); if (AlCambiar != null) AlCambiar(); });
        }
        else if (PestanaConfig == 1)
        {
            var r = new Rectangle(x0, y, ancho, 64 + 6 * 36 + 10 + 46 + 44);
            Panel(g, r);
            Texto(g, "Avisos", FNombre, CTexto, new Rectangle(r.X + 20, r.Y + 14, 200, 22), false);
            Texto(g, "Carteles que aparecen encima de cualquier juego.", FSub, CGris, new Rectangle(r.X + 20, r.Y + 36, r.Width - 170, 20), false);
            Boton(g, new Rectangle(r.Right - 20 - 110, r.Y + 16, 110, 32), "Probar", false, true, AlProbar);
            int ly = r.Y + 64;
            LineaInterruptor(g, new Rectangle(r.X + 20, ly, r.Width - 40, 36), "Batería baja (al 20% y al 10%)", Aviso, AlCambiarAviso); ly += 36;
            LineaAjuste(g, new Rectangle(r.X + 20, ly, r.Width - 40, 36), "Vibrar el control cuando avisa batería baja", "VibrarAviso", 1); ly += 36;
            LineaAjuste(g, new Rectangle(r.X + 20, ly, r.Width - 40, 36), "Recordar cargarlo al abrir un juego (menos de 30%)", "Recordatorio", 1); ly += 36;
            LineaInterruptor(g, new Rectangle(r.X + 20, ly, r.Width - 40, 36), "Carga completa (al llegar al 100%)", Completo, AlCambiarCompleto); ly += 36;
            LineaInterruptor(g, new Rectangle(r.X + 20, ly, r.Width - 40, 36), "Carga prolongada (más de 2 h enchufado al 100%)", Prolongado, AlCambiarProlongado);
            ly += 36;
            LineaAjuste(g, new Rectangle(r.X + 20, ly, r.Width - 40, 36), "Carga lenta (cable o cargador con problemas)", "AvisoLento", 1);
            ly += 36;
            int minPausa = AppBandeja.MinutosPausa();
            int guardados = AppBandeja.LeerInt("PausaMin", -1); if (guardados <= 0) guardados = minPausa > 0 ? minPausa : 120;
            LineaInterruptor(g, new Rectangle(r.X + 20, ly, r.Width - 40 - 230, 36), "Pausa para descansar", minPausa > 0, () =>
            {
                bool activa = AppBandeja.MinutosPausa() > 0;
                AppBandeja.GuardarInt("PausaActiva", activa ? 0 : 1);
                if (!activa && AppBandeja.LeerInt("PausaMin", -1) <= 0) AppBandeja.GuardarInt("PausaMin", guardados);
                if (AlCambiar != null) AlCambiar();
            });
            SelectorMinutos(g, r.Right - 20 - 214, ly + 2, guardados, minPausa > 0);
            ly += 40;
            using (var p = new Pen(CBorde)) g.DrawLine(p, r.X + 20, ly, r.Right - 20, ly);
            FilaChips(g, new Rectangle(r.X + 20, ly + 8, r.Width - 40, 30), "Sonido de los avisos", new[] { "Ninguno", "Suave", "Alerta" },
                Math.Max(0, Math.Min(2, AppBandeja.LeerInt("SonidoAviso", 0))), op => { AppBandeja.GuardarInt("SonidoAviso", op); SonidoAviso.Sonar(op); if (AlCambiar != null) AlCambiar(); });
        }
        else if (PestanaConfig == 2) PintarCartel(g, x0, y, ancho);
        else if (PestanaConfig == 3)
        {
            var ra = new Rectangle(x0, y, ancho, AltoApariencia);
            Panel(g, ra);
            Texto(g, "Apariencia", FNombre, CTexto, new Rectangle(ra.X + 20, ra.Y + 14, 200, 22), false);
            FilaChips(g, new Rectangle(ra.X + 20, ra.Y + 46, ra.Width - 40, 32), "Tema", new[] { "Automático", "Oscuro", "Claro" }, Tema, AlElegirTema);
            FilaChips(g, new Rectangle(ra.X + 20, ra.Y + 88, ra.Width - 40, 32), "Animación de carga", NombresAnim, Animacion, AlElegirAnimacion);
            LineaAjuste(g, new Rectangle(ra.X + 20, ra.Y + 130, ra.Width - 40, 36), "Modo noche: luz del control tenue", "Noche", 0);
            // Horario del modo noche con botones − / + (sin barras deslizables)
            int hy = ra.Y + 170;
            Texto(g, "Horario", FMenu, CTexto, new Rectangle(ra.X + 20, hy, 150, 32), false);
            SelectorHora(g, ra.X + 170, hy, "De", "NocheDesde", 23);
            SelectorHora(g, ra.X + 170 + 180, hy, "a", "NocheHasta", 8);
            // Colores del ícono de la barra
            int cy = hy + 44;
            using (var p = new Pen(CBorde)) g.DrawLine(p, ra.X + 20, cy - 6, ra.Right - 20, cy - 6);
            MarcarSi(g, new Rectangle(ra.X + 20, cy, ra.Width - 40, 76), "Colores del ícono");
            SelectorPorcentaje(g, ra.X + 20, cy, "Ícono amarillo debajo de", "IconoAmarillo", 50, Color.FromArgb(240, 180, 0));
            SelectorPorcentaje(g, ra.X + 20, cy + 44, "Ícono rojo debajo de", "IconoRojo", 30, Color.FromArgb(215, 40, 40));
        }
        else if (PestanaConfig == 4)
        {
            int altoAt = AltoAtajos;
            var rt = new Rectangle(x0, y, ancho, altoAt);
            Panel(g, rt);
            Texto(g, "Atajos con el control", FNombre, CTexto, new Rectangle(rt.X + 20, rt.Y + 14, 300, 22), false);
            Texto(g, "Mantené apretado Create (a la izquierda del panel táctil) y tocá otro botón.", FSub, CGris, new Rectangle(rt.X + 20, rt.Y + 36, rt.Width - 40, 20), false);
            LineaAjuste(g, new Rectangle(rt.X + 20, rt.Y + 64, rt.Width - 40, 36), "Create + Options (panel rápido) y Create + △ (widgets)", "PanelRapido", 1);
            LineaAjuste(g, new Rectangle(rt.X + 20, rt.Y + 100, rt.Width - 40, 36), "Activar los demás (volumen, música, captura y perfil)", "AtajosControl", 0);
            if (PerfilEditando < 0)
            {
                // Lista de atajos en dos columnas, para que entre todo
                var atajos = new[] {
                    new[] { "Options", "Panel rápido" }, new[] { "△", "Mostrar widgets" },
                    new[] { "↑", "Subir volumen" }, new[] { "↓", "Bajar volumen" },
                    new[] { "← / →", "Canción ant. / sig." }, new[] { "○", "Pausa / play" },
                    new[] { "□", "Sacar captura" }, new[] { "R1", "Siguiente perfil" } };
                int colW = (rt.Width - 40 - 16) / 2;
                for (int i = 0; i < atajos.Length; i++)
                {
                    int cx = rt.X + 20 + (i % 2) * (colW + 16), ay = rt.Y + 144 + (i / 2) * 34;
                    var tecla = new Rectangle(cx, ay + 3, 118, 26);
                    using (var path = Dibujo.Redondeado(tecla, Redondez(tecla)))
                    {
                        using (var b = new SolidBrush(CCaja)) g.FillPath(b, path);
                        using (var p = new Pen(CBordeBoton)) g.DrawPath(p, path);
                    }
                    Texto(g, "Create + " + atajos[i][0], FSub, CTexto, tecla, true);
                    Texto(g, atajos[i][1], FMenu, CTexto, new Rectangle(tecla.Right + 10, ay, colW - tecla.Width - 10, 32), false);
                }
            }
            PintarPerfiles(g, x0, y + altoAt + 10, ancho);
        }
        else
        {
            var rd = new Rectangle(x0, y, ancho, 96);
            Panel(g, rd);
            Texto(g, "Copia de seguridad", FNombre, CTexto, new Rectangle(rd.X + 20, rd.Y + 14, 300, 22), false);
            MarcarSi(g, Rectangle.Inflate(rd, -6, -2), "Copia de seguridad");
            Texto(g, "Configuración, historial y horas de juego.", FSub, CGris, new Rectangle(rd.X + 20, rd.Y + 38, rd.Width - 280, 20), false);
            Boton(g, new Rectangle(rd.Right - 20 - 110, rd.Y + 18, 110, 34), "Restaurar", false, true, AlRestaurarCopia);
            Boton(g, new Rectangle(rd.Right - 20 - 110 - 8 - 110, rd.Y + 18, 110, 34), "Guardar", true, true, AlGuardarCopia);
            if (!string.IsNullOrEmpty(EstadoCopia))
                Texto(g, EstadoCopia, FSub, EstadoCopia.StartsWith("No") ? CRojo : CVerde, new Rectangle(rd.X + 20, rd.Y + 64, rd.Width - 40, 20), false);

            var ru = new Rectangle(x0, rd.Bottom + 10, ancho, 96);
            Panel(g, ru);
            Texto(g, "Actualizaciones", FNombre, CTexto, new Rectangle(ru.X + 20, ru.Y + 14, 300, 22), false);
            MarcarSi(g, Rectangle.Inflate(ru, -6, -2), "Actualizaciones");
            Texto(g, "Versión instalada: " + Actualizador.Version, FSub, CGris, new Rectangle(ru.X + 20, ru.Y + 38, ru.Width - 280, 20), false);
            string est = Actualizador.Descargando ? "Descargando la versión nueva..." : Actualizador.Buscando ? "Buscando..." : Actualizador.Estado;
            if (!string.IsNullOrEmpty(est))
                Texto(g, est, FSub, Actualizador.Nueva != null ? CVerde : est.StartsWith("No") ? CRojo : CGris, new Rectangle(ru.X + 20, ru.Y + 64, ru.Width - 40, 20), false);
            bool hayNueva = Actualizador.Nueva != null;
            Boton(g, new Rectangle(ru.Right - 20 - 110, ru.Y + 18, 110, 34), "Actualizar", true, hayNueva && !Actualizador.Descargando, AlActualizar);
            Boton(g, new Rectangle(ru.Right - 20 - 110 - 8 - 110, ru.Y + 18, 110, 34), "Buscar", false, !Actualizador.Buscando, AlBuscarActualizacion);

            PintarNovedades(g, new Rectangle(x0, ru.Bottom + 10, ancho, AltoNovedades()));
        }
    }

    // ---- Batería sobre el juego ----
    const int AltoCartel = 76;
    public Action AlAlternarCartel;
    public Func<bool> CartelVisible;

    // En Configuración → Avisos: acceso rápido
    void PintarOpcionesCartel(Graphics g, Rectangle r)
    {
        Panel(g, r);
        Texto(g, "Batería sobre el juego", FNombre, CTexto, new Rectangle(r.X + 20, r.Y + 14, 300, 22), false);
        MarcarSi(g, Rectangle.Inflate(r, -6, -2), "Batería sobre el juego");
        Texto(g, "Se muestra con Ctrl+Alt+B o Create + △.", FSub, CGris, new Rectangle(r.X + 20, r.Y + 38, r.Width - 290, 20), false);
        bool vis = CartelVisible != null && CartelVisible();
        Boton(g, new Rectangle(r.Right - 20 - 130, r.Y + 21, 130, 34), "Elegir datos", "\uF009", false, true, () => { Categoria = Cat.Cartel; if (AlCambiar != null) AlCambiar(); });
        Boton(g, new Rectangle(r.Right - 20 - 130 - 8 - 110, r.Y + 21, 110, 34), vis ? "Ocultar" : "Mostrar", false, true, AlAlternarCartel);
    }

    // Pastillas que se prenden y apagan (se pueden elegir varias); ocupan justo el ancho de la fila
    void FilaMulti(Graphics g, int x0, int y, int anchoFila, DatosCartel.Opcion[] ops)
    {
        int n = ops.Length, gap = 6;
        var nat = new float[n]; float suma = 0;
        for (int i = 0; i < n; i++) { nat[i] = g.MeasureString("✓ " + ops[i].Texto, FSub).Width + 22; suma += nat[i]; }
        float sobra = Math.Max(0, anchoFila - gap * (n - 1) - suma) / n;
        float x = x0;
        for (int i = 0; i < n; i++)
        {
            var o = ops[i];
            bool on = AppBandeja.LeerInt(o.Clave, o.Pred) != 0;
            int x1 = (int)Math.Round(x), x2 = i == n - 1 ? x0 + anchoFila : (int)Math.Round(x + nat[i] + sobra);
            var rc = new Rectangle(x1, y, x2 - x1, 30);
            bool hov = rc.Contains(Mouse);
            using (var path = Dibujo.Redondeado(rc, 15))
            {
                using (var b = new SolidBrush(on ? CAzul : hov ? CSel : CCaja)) g.FillPath(b, path);
                if (!on) using (var p = new Pen(CBordeBoton)) g.DrawPath(p, path);
            }
            Texto(g, (on ? "✓ " : "") + o.Texto, FSub, on ? Color.White : CTexto, rc, true);
            string clave = o.Clave; int pred = o.Pred;
            Zonas.Add(new KeyValuePair<Rectangle, Action>(rc, () => { if (AlCambiarAjuste != null) AlCambiarAjuste(clave + "|" + pred); }));
            x += nat[i] + sobra + gap;
        }
    }

    const int AltoGrupoCartel = 62, AltoOpcionesCartel = 14 + 8 * 42;
    int AltoDatosCartel { get { return 62 + DatosCartel.Grupos.Length * AltoGrupoCartel; } }

    int AltoAtajos { get { return 64 + 72 + (PerfilEditando < 0 ? 4 * 34 + 8 : 0) + 6; } }
    int AltoCartelTab { get { return AltoDatosCartel + 10 + AltoOpcionesCartel; } }

    // Pestaña "En el juego": qué datos muestra la batería sobre el juego y cómo se ve
    void PintarCartel(Graphics g, int x0, int y0, int ancho)
    {
        var r = new Rectangle(x0, y0, ancho, AltoDatosCartel);
        Panel(g, r);
        Texto(g, "Widgets sobre el juego", FNombre, CTexto, new Rectangle(r.X + 20, r.Y + 14, 300, 22), false);
        MarcarSi(g, Rectangle.Inflate(r, -6, -2), "Widgets sobre el juego");
        Texto(g, "Tocá los datos que querés ver. Se pueden elegir varios.", FSub, CGris, new Rectangle(r.X + 20, r.Y + 36, r.Width - 170, 20), false);
        bool vis = CartelVisible != null && CartelVisible();
        Boton(g, new Rectangle(r.Right - 20 - 120, r.Y + 16, 120, 34), vis ? "Ocultar" : "Mostrar", vis ? "\uF00D" : "\uF04B", true, true, AlAlternarCartel);
        int y = r.Y + 62;
        for (int i = 0; i < DatosCartel.Grupos.Length; i++)
        {
            Texto(g, DatosCartel.Grupos[i], FMenu, CGris, new Rectangle(r.X + 20, y, 200, 20), false);
            FilaMulti(g, r.X + 20, y + 22, r.Width - 40, DatosCartel.Opciones[i]);
            y += AltoGrupoCartel;
        }

        var ro = new Rectangle(x0, r.Bottom + 10, ancho, AltoOpcionesCartel);
        Panel(g, ro);
        int oy = ro.Y + 12;
        LineaInterruptor(g, new Rectangle(ro.X + 20, oy - 2, ro.Width - 40, 36), "Atajo Ctrl+Alt+B: mostrar u ocultar", Atajo, AlCambiarAtajo, false);
        oy += 42;
        FilaChips(g, new Rectangle(ro.X + 20, oy, ro.Width - 40, 32), "Estilo", Widgets.Estilos,
            Math.Max(0, Math.Min(Widgets.Estilos.Length - 1, AppBandeja.LeerInt("CF_Estilo", 1))), op => { AppBandeja.GuardarInt("CF_Estilo", op); if (AlCambiar != null) AlCambiar(); });
        oy += 42;
        FilaChips(g, new Rectangle(ro.X + 20, oy, ro.Width - 40, 32), "Dólar", DatosCartel.TiposDolar,
            Math.Max(0, Math.Min(2, AppBandeja.LeerInt("CF_DolarTipo", 0))), op => { AppBandeja.GuardarInt("CF_DolarTipo", op); DatosCartel.Refrescar(); if (AlCambiar != null) AlCambiar(); });
        oy += 42;
        FilaChips(g, new Rectangle(ro.X + 20, oy, ro.Width - 40, 32), "Acción", DatosCartel.Acciones,
            Math.Max(0, Math.Min(DatosCartel.Acciones.Length - 1, AppBandeja.LeerInt("CF_AccionCual", 0))), op => { AppBandeja.GuardarInt("CF_AccionCual", op); DatosCartel.Refrescar(); if (AlCambiar != null) AlCambiar(); });
        oy += 42;
        // Rango de Rocket League: el modo que se muestra y el rango de ese modo (cada modo guarda el suyo)
        int modo = DatosCartel.ModoRL;
        FilaChips(g, new Rectangle(ro.X + 20, oy, ro.Width - 40, 32), "Rango RL: modo", DatosCartel.ModosRL, modo,
            op => { AppBandeja.GuardarInt("RL_Modo", op); if (AlCambiar != null) AlCambiar(); });
        oy += 42;
        FilaRango(g, new Rectangle(ro.X + 20, oy, ro.Width - 40, 32), modo);
        oy += 42;
        FilaPuntos(g, new Rectangle(ro.X + 20, oy, ro.Width - 40, 32), modo);
        oy += 42;
        FilaChips(g, new Rectangle(ro.X + 20, oy, ro.Width - 40, 32), "Leer de la pantalla", new[] { "Sí, al terminar cada partida", "No" },
            AppBandeja.LeerInt("RL_Auto", 1) == 1 ? 0 : 1, op => { AppBandeja.GuardarInt("RL_Auto", op == 0 ? 1 : 0); if (AlCambiar != null) AlCambiar(); });
    }

    // "Tus puntos": los que leyó de la pantalla, con botones para corregirlos a mano
    void FilaPuntos(Graphics g, Rectangle r, int modo)
    {
        int pts = DatosCartel.PuntosRL(modo);
        Texto(g, "Tus puntos en " + DatosCartel.ModosRL[modo], FMenu, CTexto, new Rectangle(r.X, r.Y, 150, r.Height), false);
        int x0 = r.X + 150, gap = 6;
        string[] et = { "−10", "−1", "+1", "+10" }; int[] val = { -10, -1, 1, 10 };
        int wb = 46, wc = r.Right - x0 - 4 * wb - 4 * gap;
        var caja = new Rectangle(x0 + 2 * (wb + gap), r.Y, wc, r.Height);
        using (var path = Dibujo.Redondeado(caja, Redondez(caja)))
        {
            using (var b = new SolidBrush(CCaja)) g.FillPath(b, path);
            using (var p = new Pen(CBordeBoton)) g.DrawPath(p, path);
        }
        string txt = pts == int.MinValue ? "Todavía sin leer" : pts + " puntos";
        Texto(g, txt, FSub, pts == int.MinValue ? CGris : CTexto, caja, true);
        for (int i = 0; i < 4; i++)
        {
            int xb = i < 2 ? x0 + i * (wb + gap) : caja.Right + gap + (i - 2) * (wb + gap);
            var b = new Rectangle(xb, r.Y, wb, r.Height);
            bool h = b.Contains(Mouse);
            using (var path = Dibujo.Redondeado(b, Redondez(b)))
            {
                using (var br = new SolidBrush(h ? CSel : CCaja)) g.FillPath(br, path);
                using (var p = new Pen(CBordeBoton)) g.DrawPath(p, path);
            }
            Texto(g, et[i], FSub, CTexto, b, true);
            int d = val[i];
            Zonas.Add(new KeyValuePair<Rectangle, Action>(b, () =>
            {
                int actual = DatosCartel.PuntosRL(modo);
                if (actual == int.MinValue) actual = 600;
                AppBandeja.GuardarInt("RL_Pts_" + modo, Math.Max(0, actual + d));
                if (AlCambiar != null) AlCambiar();
            }));
        }
    }

    // "‹ Diamante II ›" con el trofeo del color del rango, y la división al lado
    void FilaRango(Graphics g, Rectangle r, int modo)
    {
        int rango = DatosCartel.RangoRL(modo), div = DatosCartel.DivRL(modo), total = DatosCartel.RangosRL.Length;
        Texto(g, "Tu rango en " + DatosCartel.ModosRL[modo], FMenu, CTexto, new Rectangle(r.X, r.Y, 150, r.Height), false);
        int x0 = r.X + 150;
        bool conDiv = rango > 0 && rango < total - 1;
        int anchoSel = conDiv ? 200 : r.Right - x0;
        var sel = new Rectangle(x0, r.Y, anchoSel, r.Height);
        using (var path = Dibujo.Redondeado(sel, Redondez(sel)))
        {
            using (var b = new SolidBrush(CCaja)) g.FillPath(b, path);
            using (var p = new Pen(CBordeBoton)) g.DrawPath(p, path);
        }
        var izq = new Rectangle(sel.X, sel.Y, 30, sel.Height); var der = new Rectangle(sel.Right - 30, sel.Y, 30, sel.Height);
        Texto(g, "‹", FNombre, izq.Contains(Mouse) ? CTexto : CGris, izq, true);
        Texto(g, "›", FNombre, der.Contains(Mouse) ? CTexto : CGris, der, true);
        Iconos.Dibujar(g, DatosCartel.IcTrofeo, 13, DatosCartel.ColorRango(rango), new RectangleF(sel.X + 32, sel.Y, 18, sel.Height));
        Texto(g, DatosCartel.RangosRL[rango], FSub, CTexto, new Rectangle(sel.X + 54, sel.Y, sel.Width - 54 - 30, sel.Height), false);
        Zonas.Add(new KeyValuePair<Rectangle, Action>(izq, () => { AppBandeja.GuardarInt("RL_Rango_" + modo, (rango - 1 + total) % total); if (AlCambiar != null) AlCambiar(); }));
        Zonas.Add(new KeyValuePair<Rectangle, Action>(der, () => { AppBandeja.GuardarInt("RL_Rango_" + modo, (rango + 1) % total); if (AlCambiar != null) AlCambiar(); }));
        if (!conDiv) return;
        // División: I a IV
        int gap = 6, xd = sel.Right + 10, wd = (r.Right - xd - gap * 3) / 4;
        for (int i = 0; i < 4; i++)
        {
            var b = new Rectangle(xd + i * (wd + gap), r.Y, i == 3 ? r.Right - (xd + 3 * (wd + gap)) : wd, r.Height);
            bool s = i == div, h = b.Contains(Mouse);
            using (var path = Dibujo.Redondeado(b, Redondez(b)))
            {
                using (var br = new SolidBrush(s ? CAzul : h ? CSel : CCaja)) g.FillPath(br, path);
                if (!s) using (var p = new Pen(CBordeBoton)) g.DrawPath(p, path);
            }
            Texto(g, new[] { "I", "II", "III", "IV" }[i], FSub, s ? Color.White : CTexto, b, true);
            int ii = i;
            Zonas.Add(new KeyValuePair<Rectangle, Action>(b, () => { AppBandeja.GuardarInt("RL_Div_" + modo, ii); if (AlCambiar != null) AlCambiar(); }));
        }
    }

    public int VersionNotas;   // qué versión se está mirando en Novedades
    public int NotasDesde;     // primera pastilla visible

    void Flecha(Graphics g, Rectangle r, string s, bool activa, Action accion)
    {
        bool hov = activa && r.Contains(Mouse);
        using (var path = Dibujo.Redondeado(r, 14))
        {
            using (var b = new SolidBrush(hov ? CSel : CCaja)) g.FillPath(b, path);
            using (var p = new Pen(CBordeBoton)) g.DrawPath(p, path);
        }
        Texto(g, s, FNombre, activa ? CTexto : Color.FromArgb(90, CGris), r, true);
        if (activa) Zonas.Add(new KeyValuePair<Rectangle, Action>(r, accion));
    }
    static int AltoNovedades() { int m = 0; foreach (var n in Novedades.Notas) m = Math.Max(m, n.Length); return 62 + m * 26 + 12; }

    void PintarNovedades(Graphics g, Rectangle r)
    {
        Panel(g, r);
        Texto(g, "Novedades", FNombre, CTexto, new Rectangle(r.X + 20, r.Y + 14, 200, 22), false);
        MarcarSi(g, Rectangle.Inflate(r, -6, -2), "Novedades");
        // Pastillas de versión: 4 a la vista (la primera es la más nueva) y flechas para ver las anteriores
        const int visibles = 4, anchoP = 66, flecha = 28;
        int total = Novedades.Versiones.Length;
        NotasDesde = Math.Max(0, Math.Min(NotasDesde, Math.Max(0, total - visibles)));
        int nVis = Math.Min(visibles, total);
        int xb = r.Right - 20;
        bool hayFlechas = total > visibles;
        if (hayFlechas)
        {
            var der = new Rectangle(xb - flecha, r.Y + 12, flecha, 28); xb = der.X - 6;
            Flecha(g, der, "›", NotasDesde + visibles < total, () => { NotasDesde++; if (AlCambiar != null) AlCambiar(); });
        }
        for (int j = nVis - 1; j >= 0; j--)
        {
            int i = NotasDesde + j;
            var bt = new Rectangle(xb - anchoP, r.Y + 12, anchoP, 28);
            xb = bt.X - 6;
            bool sel = VersionNotas == i, hov = bt.Contains(Mouse);
            using (var path = Dibujo.Redondeado(bt, 14))
            {
                using (var b = new SolidBrush(sel ? CAzul : hov ? CSel : CCaja)) g.FillPath(b, path);
                if (!sel) using (var p = new Pen(CBordeBoton)) g.DrawPath(p, path);
            }
            Texto(g, Novedades.Versiones[i], FSub, sel ? Color.White : CTexto, bt, true);
            int ii = i;
            Zonas.Add(new KeyValuePair<Rectangle, Action>(bt, () => { VersionNotas = ii; if (AlCambiar != null) AlCambiar(); }));
        }
        if (hayFlechas)
        {
            var izq = new Rectangle(xb - flecha, r.Y + 12, flecha, 28);
            Flecha(g, izq, "‹", NotasDesde > 0, () => { NotasDesde--; if (AlCambiar != null) AlCambiar(); });
        }
        int v = Math.Max(0, Math.Min(VersionNotas, Novedades.Notas.Length - 1));
        string sub = Novedades.Versiones[v] == Actualizador.Version ? "Versión " + Novedades.Versiones[v] + " (la que tenés instalada)" : "Versión " + Novedades.Versiones[v];
        Texto(g, sub, FSub, CGris, new Rectangle(r.X + 20, r.Y + 38, r.Width - 40, 20), false);
        int y = r.Y + 66;
        foreach (var linea in Novedades.Notas[v])
        {
            using (var b = new SolidBrush(CAzul)) g.FillEllipse(b, r.X + 24, y + 9, 6, 6);
            Texto(g, linea, g.MeasureString(linea, FMenu).Width > r.Width - 60 ? FSub : FMenu, CTexto, new Rectangle(r.X + 40, y, r.Width - 60, 24), false);
            y += 26;
        }
    }

    // Porcentaje con − / + de a 5 (sin barras deslizables)
    void SelectorPorcentaje(Graphics g, int x, int y, string etiqueta, string nombre, int pred, Color muestra)
    {
        int v = AppBandeja.LeerInt(nombre, pred);
        Texto(g, etiqueta, FMenu, CTexto, new Rectangle(x, y, 230, 32), false);
        // Mismas columnas que el horario del modo noche
        var menos = new Rectangle(x + 150 + 32, y, 32, 32);
        var valor = new Rectangle(menos.Right + 4, y, 64, 32);
        var mas = new Rectangle(valor.Right + 4, y, 32, 32);
        foreach (var bt in new[] { menos, mas })
            using (var path = Dibujo.Redondeado(bt, Redondez(bt)))
            {
                using (var b = new SolidBrush(bt.Contains(Mouse) ? CSel : CCaja)) g.FillPath(b, path);
                using (var p = new Pen(CBordeBoton)) g.DrawPath(p, path);
            }
        Texto(g, "−", FNombre, CTexto, menos, true);
        Texto(g, "+", FNombre, CTexto, mas, true);
        Texto(g, v + "%", FNombre, CTexto, valor, true);
        using (var b = new SolidBrush(muestra)) using (var path = Dibujo.Redondeado(new RectangleF(mas.Right + 14, y + 6, 20, 20), 5)) g.FillPath(b, path);
        // El rojo nunca puede quedar por encima del amarillo
        int min = nombre == "IconoAmarillo" ? AppBandeja.LeerInt("IconoRojo", 30) : 5;
        int max = nombre == "IconoRojo" ? AppBandeja.LeerInt("IconoAmarillo", 50) : 95;
        Zonas.Add(new KeyValuePair<Rectangle, Action>(menos, () => { AppBandeja.GuardarInt(nombre, Math.Max(min, v - 5)); if (AlCambiarAjuste != null) AlCambiarAjuste("¤"); }));
        Zonas.Add(new KeyValuePair<Rectangle, Action>(mas, () => { AppBandeja.GuardarInt(nombre, Math.Min(max, v + 5)); if (AlCambiarAjuste != null) AlCambiarAjuste("¤"); }));
    }

    void SelectorHora(Graphics g, int x, int y, string etiqueta, string nombre, int pred)
    {
        int h = AppBandeja.LeerInt(nombre, pred);
        Texto(g, etiqueta, FMenu, CGris, new Rectangle(x, y, 30, 32), false);
        var menos = new Rectangle(x + 32, y, 32, 32);
        var valor = new Rectangle(menos.Right + 4, y, 64, 32);
        var mas = new Rectangle(valor.Right + 4, y, 32, 32);
        foreach (var bt in new[] { menos, mas })
        {
            using (var path = Dibujo.Redondeado(bt, Redondez(bt)))
            {
                using (var b = new SolidBrush(bt.Contains(Mouse) ? CSel : CCaja)) g.FillPath(b, path);
                using (var p = new Pen(CBordeBoton)) g.DrawPath(p, path);
            }
        }
        Texto(g, "−", FNombre, CTexto, menos, true);
        Texto(g, "+", FNombre, CTexto, mas, true);
        Texto(g, h.ToString("00") + ":00", FNombre, CTexto, valor, true);
        Zonas.Add(new KeyValuePair<Rectangle, Action>(menos, () => { AppBandeja.GuardarInt(nombre, (h + 23) % 24); if (AlCambiarAjuste != null) AlCambiarAjuste("§"); }));
        Zonas.Add(new KeyValuePair<Rectangle, Action>(mas, () => { AppBandeja.GuardarInt(nombre, (h + 1) % 24); if (AlCambiarAjuste != null) AlCambiarAjuste("§"); }));
    }

    // ================= Perfiles =================
    const int AltoFilaPerfil = 56, AltoEdicion = 214;
    int AltoPerfiles()
    {
        int n = AppBandeja.LeerPerfiles().Count;
        return 70 + Math.Max(1, n) * AltoFilaPerfil + (PerfilEditando >= 0 && PerfilEditando < n ? AltoEdicion : 0) + 10;
    }

    static string Resumen(AppBandeja.Perfil p)
    {
        var partes = new List<string>();
        partes.Add(p.Color == -1 ? "Original" : p.Color == -2 ? "Según batería" : "Color");
        if (p.Ahorro) partes.Add("Ahorro");
        if (p.Leds) partes.Add("Lucecitas");
        if (p.Gatillos > 0) partes.Add("Gatillos " + NombresGatillo[p.Gatillos].ToLower());
        return string.Join(" · ", partes.ToArray());
    }

    void PintarPerfiles(Graphics g, int x0, int y, int ancho)
    {
        var lista = AppBandeja.LeerPerfiles();
        int activo = AppBandeja.LeerInt("PerfilActivo", -1);
        var r = new Rectangle(x0, y, ancho, AltoPerfiles());
        Panel(g, r);
        Texto(g, "Perfiles", FNombre, CTexto, new Rectangle(r.X + 20, r.Y + 14, 200, 22), false);
        MarcarSi(g, Rectangle.Inflate(r, -6, -2), "Perfiles");
        Texto(g, "Varias opciones juntas, con un solo clic.", FSub, CGris, new Rectangle(r.X + 20, r.Y + 36, r.Width - 190, 20), false);
        Boton(g, new Rectangle(r.Right - 20 - 140, r.Y + 16, 140, 34), "+ Nuevo perfil", true, lista.Count < 4, () =>
        {
            var l = AppBandeja.LeerPerfiles();
            var p = new AppBandeja.Perfil { Nombre = "Perfil " + (l.Count + 1) };
            var d = Datos.Find(x => x.EsDualSense);
            if (d != null) { p.Color = AppBandeja.LeerColor(d.Clave); p.Ahorro = AppBandeja.LeerAhorro(d.Clave); p.Leds = AppBandeja.LeerInt("LedsBateria_" + d.Clave, 0) != 0; }
            l.Add(p); AppBandeja.GuardarPerfiles(l);
            PerfilEditando = l.Count - 1;
            if (AlCambiar != null) AlCambiar();
        });
        int fy = r.Y + 66;
        if (lista.Count == 0)
        {
            Texto(g, "Todavía no hay perfiles. Tocá \"+ Nuevo perfil\" para guardar la configuración actual.", FSub, CGris, new Rectangle(r.X + 20, fy, r.Width - 40, AltoFilaPerfil), false);
            return;
        }
        for (int i = 0; i < lista.Count; i++)
        {
            var p = lista[i]; int ii = i;
            using (var pen = new Pen(CBorde)) g.DrawLine(pen, r.X + 20, fy, r.Right - 20, fy);
            // Muestra de color
            var punto = new Rectangle(r.X + 20, fy + 18, 20, 20);
            if (p.Color >= 0) using (var b = new SolidBrush(Color.FromArgb(255, (p.Color >> 16) & 255, (p.Color >> 8) & 255, p.Color & 255))) g.FillEllipse(b, punto);
            else if (p.Color == -2) using (var lg = new LinearGradientBrush(punto, Color.Red, Color.Lime, 0f)) g.FillEllipse(lg, punto);
            else using (var b = new SolidBrush(Color.FromArgb(40, 80, 255))) g.FillEllipse(b, punto);
            int anchoTxt = r.Width - 40 - 32 - 256;
            Texto(g, p.Nombre, FNombre, CTexto, new Rectangle(r.X + 52, fy + 8, anchoTxt, 22), false);
            Texto(g, Resumen(p), FSub, CGris, new Rectangle(r.X + 52, fy + 30, anchoTxt, 18), false);
            // Botones: Usar / Editar / Borrar
            int bx = r.Right - 20;
            bool confirmar = PerfilABorrar == i && (DateTime.Now - ConfirmarBorrado).TotalSeconds < 4;
            Boton(g, new Rectangle(bx - 84, fy + 12, 84, 32), confirmar ? "¿Seguro?" : "Borrar", false, true, () =>
            {
                if (PerfilABorrar == ii && (DateTime.Now - ConfirmarBorrado).TotalSeconds < 4)
                {
                    var l = AppBandeja.LeerPerfiles(); l.RemoveAt(ii); AppBandeja.GuardarPerfiles(l);
                    int act = AppBandeja.LeerInt("PerfilActivo", -1);
                    if (act == ii) AppBandeja.GuardarInt("PerfilActivo", -1); else if (act > ii) AppBandeja.GuardarInt("PerfilActivo", act - 1);
                    PerfilABorrar = -1; PerfilEditando = -1;
                }
                else { PerfilABorrar = ii; ConfirmarBorrado = DateTime.Now; }
                if (AlCambiar != null) AlCambiar();
            });
            Boton(g, new Rectangle(bx - 84 - 8 - 78, fy + 12, 78, 32), PerfilEditando == i ? "Cerrar" : "Editar", false, true,
                () => { PerfilEditando = PerfilEditando == ii ? -1 : ii; if (AlCambiar != null) AlCambiar(); });
            var bu = new Rectangle(bx - 84 - 8 - 78 - 8 - 76, fy + 12, 76, 32);
            if (activo == i) Texto(g, "En uso", FBoton, CVerde, bu, true);
            else Boton(g, bu, "Usar", true, true, () => { if (AlUsarPerfil != null) AlUsarPerfil(ii); });
            fy += AltoFilaPerfil;

            if (PerfilEditando == i) { PintarEdicionPerfil(g, new Rectangle(r.X + 20, fy, r.Width - 40, AltoEdicion), lista, i); fy += AltoEdicion; }
        }
    }

    void PintarEdicionPerfil(Graphics g, Rectangle r, List<AppBandeja.Perfil> lista, int i)
    {
        var p = lista[i];
        Action guardar = () => { AppBandeja.GuardarPerfiles(lista); if (AlCambiar != null) AlCambiar(); };
        using (var path = Dibujo.Redondeado(r, 8)) using (var b = new SolidBrush(CCaja)) g.FillPath(b, path);
        int y = r.Y + 10, xl = r.X + 16, xc = r.X + 130;
        // Nombre (se edita escribiendo en el recuadro)
        Texto(g, "Nombre", FMenu, CTexto, new Rectangle(xl, y, 110, 32), false);
        var caja = new Rectangle(xc, y, 240, 32);
        using (var path = Dibujo.Redondeado(caja, Redondez(caja)))
        {
            using (var b = new SolidBrush(CTarjeta)) g.FillPath(b, path);
            using (var pen = new Pen(caja.Contains(Mouse) ? CAzul : CBordeBoton)) g.DrawPath(pen, path);
        }
        Texto(g, p.Nombre + "  ✎", FMenu, CTexto, new Rectangle(caja.X + 10, caja.Y, caja.Width - 16, caja.Height), false);
        Zonas.Add(new KeyValuePair<Rectangle, Action>(caja, () => { if (AlRenombrar != null) AlRenombrar(i, caja); }));
        y += 42;
        // Color
        Texto(g, "Luz", FMenu, CTexto, new Rectangle(xl, y, 110, 30), false);
        int px = xc;
        foreach (var op in new[] { new KeyValuePair<int, string>(-1, "Original"), new KeyValuePair<int, string>(-2, "Según batería") })
        {
            var ch = new Rectangle(px, y, op.Key == -1 ? 72 : 104, 30);
            bool sel = p.Color == op.Key;
            using (var path = Dibujo.Redondeado(ch, Redondez(ch)))
            {
                using (var b = new SolidBrush(sel ? CAzul : ch.Contains(Mouse) ? CSel : CTarjeta)) g.FillPath(b, path);
                if (!sel) using (var pen = new Pen(CBordeBoton)) g.DrawPath(pen, path);
            }
            Texto(g, op.Value, FSub, sel ? Color.White : CTexto, ch, true);
            int v = op.Key;
            Zonas.Add(new KeyValuePair<Rectangle, Action>(ch, () => { p.Color = v; guardar(); }));
            px = ch.Right + 8;
        }
        px += 6;
        int paso = Math.Min(30, (r.Right - 12 - px) / Colores.Length);
        int diam = Math.Min(22, paso - 6);
        foreach (int col in Colores)
        {
            var rr = new Rectangle(px, y + 15 - diam / 2, diam, diam);
            if (p.Color == col || rr.Contains(Mouse)) using (var pen = new Pen(p.Color == col ? CTexto : CGris, 2f)) g.DrawEllipse(pen, rr.X - 3, rr.Y - 3, rr.Width + 6, rr.Height + 6);
            using (var b = new SolidBrush(Color.FromArgb(255, (col >> 16) & 255, (col >> 8) & 255, col & 255))) g.FillEllipse(b, rr);
            int cc = col;
            Zonas.Add(new KeyValuePair<Rectangle, Action>(Rectangle.Inflate(rr, 3, 3), () => { p.Color = cc; guardar(); }));
            px += paso;
        }
        y += 40;
        LineaInterruptor(g, new Rectangle(xl, y, r.Width - 32, 36), "Modo ahorro (luz tenue)", p.Ahorro, () => { p.Ahorro = !p.Ahorro; guardar(); }); y += 36;
        LineaInterruptor(g, new Rectangle(xl, y, r.Width - 32, 36), "Lucecitas de jugador = batería", p.Leds, () => { p.Leds = !p.Leds; guardar(); }); y += 42;
        FilaChips(g, new Rectangle(xl, y, r.Width - 32, 30), "Gatillos", NombresGatillo, p.Gatillos, op => { p.Gatillos = op; guardar(); });
    }

    // Tiempo con botones − / + de a 15 minutos (sin barras deslizables)
    void SelectorMinutos(Graphics g, int x, int y, int minutos, bool habilitado)
    {
        Texto(g, "Cada", FMenu, habilitado ? CGris : CBorde, new Rectangle(x, y, 40, 32), false);
        var menos = new Rectangle(x + 42, y, 32, 32);
        var valor = new Rectangle(menos.Right + 4, y, 98, 32);
        var mas = new Rectangle(valor.Right + 4, y, 32, 32);
        foreach (var bt in new[] { menos, mas })
            using (var path = Dibujo.Redondeado(bt, Redondez(bt)))
            {
                using (var b = new SolidBrush(habilitado && bt.Contains(Mouse) ? CSel : CCaja)) g.FillPath(b, path);
                using (var p = new Pen(CBordeBoton)) g.DrawPath(p, path);
            }
        Color c = habilitado ? CTexto : CGris;
        Texto(g, "−", FNombre, c, menos, true);
        Texto(g, "+", FNombre, c, mas, true);
        Texto(g, Juegos.Horas(minutos * 60), FNombre, c, valor, true);
        if (!habilitado) return;
        Zonas.Add(new KeyValuePair<Rectangle, Action>(menos, () => { AppBandeja.GuardarInt("PausaMin", Math.Max(15, minutos - 15)); if (AlCambiar != null) AlCambiar(); }));
        Zonas.Add(new KeyValuePair<Rectangle, Action>(mas, () => { AppBandeja.GuardarInt("PausaMin", Math.Min(480, minutos + 15)); if (AlCambiar != null) AlCambiar(); }));
    }

    void PintarResultados(Graphics g, int x0, int ancho)
    {
        var res = Resultados();
        var r = new Rectangle(x0, Arriba, ancho, 56 + Math.Max(1, Math.Min(8, res.Count)) * 46);
        Panel(g, r);
        Texto(g, res.Count == 0 ? "No se encontró nada para \"" + Busqueda + "\"" : "Resultados para \"" + Busqueda + "\"", FNombre, CTexto, new Rectangle(r.X + 20, r.Y + 14, r.Width - 40, 22), false);
        if (res.Count == 0) { Texto(g, "Probá con otra palabra, por ejemplo: luz, sonido, apagar, perfil.", FSub, CGris, new Rectangle(r.X + 20, r.Y + 56, r.Width - 40, 22), false); return; }
        int y = r.Y + 50;
        foreach (var e in res.GetRange(0, Math.Min(8, res.Count)))
        {
            var fila = new Rectangle(r.X + 10, y, r.Width - 20, 42);
            bool hover = fila.Contains(Mouse);
            if (hover) using (var path = Dibujo.Redondeado(fila, 7)) using (var b = new SolidBrush(CSel)) g.FillPath(b, path);
            int tab = int.Parse(e[1]);
            Texto(g, e[0], FMenu, CTexto, new Rectangle(fila.X + 10, fila.Y, fila.Width - 160, fila.Height), false);
            Texto(g, "Ir a " + NombresPestanas[tab] + "  ›", FSub, CAzul, new Rectangle(fila.Right - 150, fila.Y, 140, fila.Height), false);
            string texto = e[0];
            Zonas.Add(new KeyValuePair<Rectangle, Action>(fila, () =>
            {
                PestanaConfig = tab; Resaltar = texto; ResaltarHasta = DateTime.Now.AddSeconds(3);
                Busqueda = ""; if (AlLimpiarBusqueda != null) AlLimpiarBusqueda();
                if (AlCambiar != null) AlCambiar();
            }));
            y += 46;
        }
    }

    // Interruptor guardado directamente como ajuste (1 = activado)
    void LineaAjuste(Graphics g, Rectangle r, string texto, string nombre, int predeterminado)
    {
        bool activo = AppBandeja.LeerInt(nombre, predeterminado) != 0;
        LineaInterruptor(g, r, texto, activo, () => { if (AlCambiarAjuste != null) AlCambiarAjuste(nombre + "|" + predeterminado); });
    }

    // ================= Horas de juego =================
    void PintarJuegos(Graphics g, int x0, int ancho)
    {
        var lista = Juegos.Ordenados();
        int hoy = 0, semana = 0;
        foreach (var j in lista) { hoy += j.Hoy; semana += j.Semana; }
        int y = Arriba, gap = 10, w = (ancho - gap * 2) / 3;
        Dato(g, new Rectangle(x0, y, w, 84), "Hoy", Juegos.Horas(hoy), "Con el control en uso", CGris);
        Dato(g, new Rectangle(x0 + w + gap, y, w, 84), "Últimos 7 días", Juegos.Horas(semana), "Por día: ~" + Juegos.Horas(semana / 7), CGris);
        Dato(g, new Rectangle(x0 + (w + gap) * 2, y, ancho - (w + gap) * 2, 84), "Más jugado", lista.Count > 0 ? lista[0].Nombre : "–",
            lista.Count > 0 ? Juegos.Horas(lista[0].Semana) + " esta semana" : "Todavía sin datos", CGris);
        y += 94;
        if (lista.Count == 0)
        {
            using (var sf = new StringFormat { Alignment = StringAlignment.Center })
            using (var b = new SolidBrush(CGris))
                g.DrawString("Todavía no hay horas registradas.\nSe cuentan solas mientras jugás con el control conectado.", FVacio, b, new RectangleF(x0, y + 30, ancho, 60), sf);
            return;
        }
        for (int i = 0; i < Math.Min(5, lista.Count); i++)
        {
            var j = lista[i];
            var r = new Rectangle(x0, y, ancho, AltoJuego);
            Panel(g, r);
            // Imagen de Steam (o el ícono del juego)
            var slot = new Rectangle(r.X + 8, r.Y + 8, 146, r.Height - 16);
            var img = Juegos.ImagenDe(j);
            using (var path = Dibujo.Redondeado(slot, 7))
            {
                var est = g.Save();
                g.SetClip(path);
                if (img != null)
                {
                    var im = g.InterpolationMode; g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    float esc = Math.Max(slot.Width / (float)img.Width, slot.Height / (float)img.Height);
                    float iw = img.Width * esc, ih = img.Height * esc;
                    g.DrawImage(img, slot.X + (slot.Width - iw) / 2, slot.Y + (slot.Height - ih) / 2, iw, ih);
                    g.InterpolationMode = im;
                }
                else
                {
                    using (var lg = new LinearGradientBrush(slot, Color.FromArgb(60, 70, 110), Color.FromArgb(30, 32, 48), 45f)) g.FillRectangle(lg, slot);
                    var ic = Juegos.IconoDe(j);
                    if (ic != null) g.DrawImage(ic, new Rectangle(slot.X + (slot.Width - 32) / 2, slot.Y + (slot.Height - 32) / 2, 32, 32));
                    else Iconos.Dibujar(g, "\uF11B", 28, Color.White, slot);
                }
                g.Restore(est);
            }
            int xt = slot.Right + 16, wt = r.Right - 20 - 70 - 8 - 120 - 16 - xt;
            Texto(g, j.Nombre, FNombreGrande, CTexto, new Rectangle(xt, r.Y + 16, wt, 24), false);
            string ult = j.Ultima.Date == DateTime.Today ? "Hoy" : j.Ultima.Date == DateTime.Today.AddDays(-1) ? "Ayer" : j.Ultima.ToString("dd/MM");
            Texto(g, "Total " + Juegos.Horas(j.Total) + " · " + ult, FSub, CGris, new Rectangle(xt, r.Y + 44, wt, 20), false);

            // Horas de la semana + botón de luz para este juego
            using (var sf = new StringFormat { Alignment = StringAlignment.Far })
            {
                using (var b = new SolidBrush(CTexto)) g.DrawString(Juegos.Horas(j.Semana), FPorcGrande, b, new RectangleF(r.Right - 20 - 150, r.Y + 12, 150, 28), sf);
            }
            int luz = AppBandeja.LeerInt("LuzJuego_" + j.Exe, -1);
            int gat = AppBandeja.LeerInt("Gatillo_" + j.Exe, 0);
            string exe = j.Exe;
            // Botón Gatillos
            var bgt = new Rectangle(r.Right - 20 - 70 - 8 - 120, r.Y + 46, 120, 26);
            using (var path = Dibujo.Redondeado(bgt, Redondez(bgt)))
            {
                using (var b = new SolidBrush(bgt.Contains(Mouse) || JuegoExpandido == exe + "|g" ? CSel : CCaja)) g.FillPath(b, path);
                using (var p = new Pen(CBordeBoton)) g.DrawPath(p, path);
            }
            Texto(g, gat > 0 ? "Gatillos: " + NombresGatillo[gat] : "Gatillos", FSub, gat > 0 ? CAzul : CTexto, bgt, true);
            Zonas.Add(new KeyValuePair<Rectangle, Action>(bgt, () => { JuegoExpandido = JuegoExpandido == exe + "|g" ? null : exe + "|g"; if (AlCambiar != null) AlCambiar(); }));
            // Botón Luz
            var bl = new Rectangle(r.Right - 20 - 70, r.Y + 46, 70, 26);
            using (var path = Dibujo.Redondeado(bl, Redondez(bl)))
            {
                using (var b = new SolidBrush(bl.Contains(Mouse) || JuegoExpandido == exe ? CSel : CCaja)) g.FillPath(b, path);
                using (var p = new Pen(CBordeBoton)) g.DrawPath(p, path);
            }
            Texto(g, "Luz", FSub, CTexto, new Rectangle(bl.X + 10, bl.Y, 30, bl.Height), false);
            var punto = new Rectangle(bl.Right - 26, bl.Y + 6, 14, 14);
            if (luz >= 0) using (var b = new SolidBrush(Color.FromArgb(255, (luz >> 16) & 255, (luz >> 8) & 255, luz & 255))) g.FillEllipse(b, punto);
            else using (var p = new Pen(CGris, 1.5f)) { g.DrawEllipse(p, punto); g.DrawLine(p, punto.X + 3, punto.Bottom - 3, punto.Right - 3, punto.Y + 3); }
            Zonas.Add(new KeyValuePair<Rectangle, Action>(bl, () => { JuegoExpandido = JuegoExpandido == exe ? null : exe; if (AlCambiar != null) AlCambiar(); }));
            y += AltoJuego + Separacion;

            // Grilla de colores para este juego
            if (JuegoExpandido == j.Exe)
            {
                var rx = new Rectangle(x0 + 20, y - 4, ancho - 40, 46);
                Texto(g, "Luz del control en este juego:", FSub, CGris, new Rectangle(rx.X, rx.Y, 200, rx.Height), false);
                int px = rx.X + 206;
                var sin = new Rectangle(px, rx.Y + 8, 70, 30);
                using (var path = Dibujo.Redondeado(sin, Redondez(sin)))
                {
                    using (var b = new SolidBrush(luz < 0 ? CAzul : sin.Contains(Mouse) ? CSel : CCaja)) g.FillPath(b, path);
                    if (luz >= 0) using (var p = new Pen(CBordeBoton)) g.DrawPath(p, path);
                }
                Texto(g, "Ninguna", FSub, luz < 0 ? Color.White : CTexto, sin, true);
                Zonas.Add(new KeyValuePair<Rectangle, Action>(sin, () => { AppBandeja.BorrarValor("LuzJuego_" + exe); if (AlCambioLuzJuego != null) AlCambioLuzJuego(); }));
                px = sin.Right + 12;
                int paso = Math.Min(34, (rx.Right - px) / Colores.Length);
                foreach (int col in Colores)
                {
                    var rr = new Rectangle(px, rx.Y + 10, 26, 26);
                    bool sel = luz == col;
                    if (sel || rr.Contains(Mouse)) using (var p = new Pen(sel ? CTexto : CGris, 2.2f)) g.DrawEllipse(p, rr.X - 3, rr.Y - 3, rr.Width + 6, rr.Height + 6);
                    using (var b = new SolidBrush(Color.FromArgb(255, (col >> 16) & 255, (col >> 8) & 255, col & 255))) g.FillEllipse(b, rr);
                    int cc = col;
                    Zonas.Add(new KeyValuePair<Rectangle, Action>(Rectangle.Inflate(rr, 3, 3), () => { AppBandeja.GuardarInt("LuzJuego_" + exe, cc); if (AlCambioLuzJuego != null) AlCambioLuzJuego(); }));
                    px += paso;
                }
                y += 54;
            }
            // Opciones de gatillos para este juego
            if (JuegoExpandido == exe + "|g")
            {
                var rx = new Rectangle(x0 + 20, y - 4, ancho - 40, 46);
                FilaChips(g, new Rectangle(rx.X, rx.Y + 8, rx.Width, 30), "Gatillos en este juego:", NombresGatillo, gat,
                    op => { if (op == 0) AppBandeja.BorrarValor("Gatillo_" + exe); else AppBandeja.GuardarInt("Gatillo_" + exe, op); if (AlCambioGatilloJuego != null) AlCambioGatilloJuego(); });
                y += 54;
            }
        }
    }

    static readonly string[] NombresGatillo = { "Ninguno", "Suave", "Firme", "Tipo arma" };

    public DateTime ConfirmarReinicio = DateTime.MinValue;
    void PintarBotones(Graphics g, int x0, int ancho, Dispositivo d)
    {
        Boton(g, new Rectangle(x0 + ancho - 100, 22, 100, 34), "Volver", "\uF060", false, true, () => { Categoria = Cat.Detalle; if (AlCambiar != null) AlCambiar(); });
        if (d == null) return;
        int y = Arriba;
        var rc = new Rectangle(x0, y, ancho, 64);
        Panel(g, rc);
        bool contando = AppBandeja.LeerInt("ContarBotones", 0) != 0;
        LineaAjuste(g, new Rectangle(rc.X + 20, rc.Y + 14, rc.Width - 40 - 190, 36), "Contar los botones que apretás", "ContarBotones", 0);
        bool confirmar = (DateTime.Now - ConfirmarReinicio).TotalSeconds < 4;
        var dd = d;
        Boton(g, new Rectangle(rc.Right - 20 - 170, rc.Y + 15, 170, 34), confirmar ? "¿Seguro? Tocá otra vez" : "Reiniciar cuentas", false, true, () =>
        {
            if ((DateTime.Now - ConfirmarReinicio).TotalSeconds < 4) { Botones.Reiniciar(dd.Clave); ConfirmarReinicio = DateTime.MinValue; }
            else ConfirmarReinicio = DateTime.Now;
            if (AlCambiar != null) AlCambiar();
        });
        y += 74;

        var r = new Rectangle(x0, y, ancho, 320);
        Panel(g, r);
        var c = Botones.De(d.Clave);
        long max = 1, total = 0; foreach (var v in c) { max = Math.Max(max, v); total += v; }
        Texto(g, total == 0 ? (contando ? "Todavía no apretaste ningún botón." : "Activá el contador para empezar a medir.") : "Total: " + total.ToString("N0") + " pulsaciones",
            FSub, CGris, new Rectangle(r.X + 20, r.Y + 12, r.Width - 280, 20), false);

        // Esquema del control: cada botón coloreado según cuánto se usó
        int cx = r.X + r.Width / 2, top = r.Y + 44;
        Action<int, Rectangle> B = (i, rr) =>
        {
            float t = (float)c[i] / max;
            Color col = c[i] == 0 ? CCaja : Mezcla(Color.FromArgb(60, 120, 230), Color.FromArgb(240, 70, 60), t);
            using (var path = Dibujo.Redondeado(rr, 7))
            {
                using (var b = new SolidBrush(col)) g.FillPath(b, path);
                using (var p = new Pen(CBordeBoton)) g.DrawPath(p, path);
            }
            var arriba = new Rectangle(rr.X, rr.Y + 2, rr.Width, rr.Height / 2);
            var abajo = new Rectangle(rr.X, rr.Y + rr.Height / 2 - 2, rr.Width, rr.Height / 2);
            Color letra = c[i] == 0 ? CTexto : Color.White;
            Texto(g, Botones.Nombres[i], i < 8 ? FNombre : FSub, letra, arriba, true);
            Texto(g, c[i].ToString("N0"), FSub, letra, abajo, true);
        };
        int w = 62, h = 44;
        // Gatillos y bumpers
        B(10, new Rectangle(cx - 250, top, w, h)); B(8, new Rectangle(cx - 182, top, w, h));
        B(9, new Rectangle(cx + 120, top, w, h)); B(11, new Rectangle(cx + 188, top, w, h));
        // Centro: Create, panel, Options
        B(14, new Rectangle(cx - 110, top, w + 10, h)); B(17, new Rectangle(cx - 34, top, 68, h)); B(15, new Rectangle(cx + 38, top, w + 10, h));
        // Cruceta
        int dy = top + 66, dx = cx - 186;
        B(0, new Rectangle(dx, dy, w, h)); B(2, new Rectangle(dx - 66, dy + 48, w, h)); B(3, new Rectangle(dx + 66, dy + 48, w, h)); B(1, new Rectangle(dx, dy + 96, w, h));
        // Botones de acción
        int ax = cx + 124;
        B(4, new Rectangle(ax, dy, w, h)); B(7, new Rectangle(ax - 66, dy + 48, w, h)); B(5, new Rectangle(ax + 66, dy + 48, w, h)); B(6, new Rectangle(ax, dy + 96, w, h));
        // PS, Mute y palancas
        B(16, new Rectangle(cx - 31, dy + 26, w, h)); B(18, new Rectangle(cx - 31, dy + 76, w, h));
        B(12, new Rectangle(cx - 112, dy + 150, w + 10, h)); B(13, new Rectangle(cx + 40, dy + 150, w + 10, h));

        // Referencia de colores (arriba a la derecha)
        int ly = r.Y + 12, lx = r.Right - 20 - 236;
        Texto(g, "Menos", FSub, CGris, new Rectangle(lx, ly, 50, 20), false);
        for (int i = 0; i < 36; i++)
            using (var b = new SolidBrush(Mezcla(Color.FromArgb(60, 120, 230), Color.FromArgb(240, 70, 60), i / 35f))) g.FillRectangle(b, lx + 50 + i * 4, ly + 5, 4, 10);
        Texto(g, "Más", FSub, CGris, new Rectangle(lx + 50 + 150, ly, 40, 20), false);
    }

    // ================= Estadísticas de carga =================
    void PintarCargas(Graphics g, int x0, int ancho, Dispositivo d)
    {
        Boton(g, new Rectangle(x0 + ancho - 100, 22, 100, 34), "Volver", "\uF060", false, true, () => { Categoria = Cat.Detalle; if (AlCambiar != null) AlCambiar(); });
        if (d == null) return;
        var l = Cargas.De(d.Clave);
        int y = Arriba, gap = 10, w = (ancho - gap * 2) / 3;
        int cant; double total = Cargas.MinutosCompleta(l, out cant);
        // ¿En qué puerto carga más rápido?
        var puertos = new List<string>();
        foreach (var c in l) if (!puertos.Contains(c.Puerto)) puertos.Add(c.Puerto);
        puertos.Sort();
        string mejor = "–"; double mejorMin = double.MaxValue;
        foreach (var p in puertos) { int n; double m = Cargas.MinutosCompleta(l.FindAll(c => c.Puerto == p), out n); if (m > 0 && m < mejorMin) { mejorMin = m; mejor = p; } }
        Dato(g, new Rectangle(x0, y, w, 84), "Cargas registradas", cant.ToString(), cant == 0 ? "Se guardan solas" : "Desde la primera", CGris);
        Dato(g, new Rectangle(x0 + w + gap, y, w, 84), "De 0 a 100% tarda", cant == 0 ? "–" : "~" + Historial.Duracion(total / 60), "Promedio", CGris);
        Dato(g, new Rectangle(x0 + (w + gap) * 2, y, ancho - (w + gap) * 2, 84), "Carga más rápido en", mejor, puertos.Count > 1 ? "Comparando puertos" : "Probá en otro puerto", CGris);
        y += 94;

        // Comparación por puerto
        var rp = new Rectangle(x0, y, ancho, 136);
        Panel(g, rp);
        Texto(g, "Tiempo de carga completa según el puerto", FNombre, CTexto, new Rectangle(rp.X + 20, rp.Y + 12, rp.Width - 40, 22), false);
        string[] tipos = { "USB 3.0", "USB 2.0", "Cable USB" };
        double maxMin = 1; foreach (var t in tipos) { int n; maxMin = Math.Max(maxMin, Cargas.MinutosCompleta(l.FindAll(c => c.Puerto == t), out n)); }
        int fy = rp.Y + 44;
        foreach (var t in tipos)
        {
            int n; double m = Cargas.MinutosCompleta(l.FindAll(c => c.Puerto == t), out n);
            if (t == "Cable USB" && n == 0) continue;   // solo si alguna vez no se pudo saber el puerto
            Texto(g, t, FMenu, CTexto, new Rectangle(rp.X + 20, fy, 110, 26), false);
            var pista = new RectangleF(rp.X + 130, fy + 10, rp.Width - 130 - 200, 8);
            using (var path = Dibujo.Redondeado(pista, 4)) using (var b = new SolidBrush(CPista)) g.FillPath(b, path);
            if (n > 0) using (var path = Dibujo.Redondeado(new RectangleF(pista.X, pista.Y, Math.Max(8, pista.Width * (float)(m / maxMin)), 8), 4)) using (var b = new SolidBrush(t == mejor ? CVerde : CAzul)) g.FillPath(b, path);
            Texto(g, n == 0 ? "Sin datos" : "~" + Historial.Duracion(m / 60) + " (" + n + (n == 1 ? " carga)" : " cargas)"), FSub, n == 0 ? CGris : CTexto, new Rectangle(rp.Right - 190, fy, 170, 26), false);
            fy += 30;
        }
        y += 146;

        // Últimas cargas
        var ru = new Rectangle(x0, y, ancho, AltoUltimasCargas(l.Count));
        Panel(g, ru);
        Texto(g, "Últimas cargas", FNombre, CTexto, new Rectangle(ru.X + 20, ru.Y + 12, 200, 22), false);
        int ly = ru.Y + 44;
        if (l.Count == 0) Texto(g, "Todavía no hay cargas. Se anotan solas cada vez que cargás el control.", FSub, CGris, new Rectangle(ru.X + 20, ly, ru.Width - 40, 24), false);
        for (int i = l.Count - 1, k = 0; i >= 0 && k < 5; i--, k++)
        {
            var c = l[i];
            using (var p = new Pen(CBorde)) g.DrawLine(p, ru.X + 20, ly, ru.Right - 20, ly);
            Texto(g, c.Inicio.ToString("dd/MM HH:mm"), FMenu, CTexto, new Rectangle(ru.X + 20, ly, 120, 32), false);
            Texto(g, c.Puerto, FMenu, CGris, new Rectangle(ru.X + 150, ly, 110, 32), false);
            Texto(g, c.Desde + "% → " + c.Hasta + "%", FMenu, CTexto, new Rectangle(ru.X + 270, ly, 120, 32), false);
            Texto(g, Historial.Duracion((c.Fin - c.Inicio).TotalHours), FMenu, CTexto, new Rectangle(ru.Right - 20 - 120, ly, 120, 32), false);
            ly += 32;
        }
    }

    // ================= Alcance del Bluetooth =================
    void PintarAlcance(Graphics g, int x0, int ancho, Dispositivo d)
    {
        Boton(g, new Rectangle(x0 + ancho - 100, 22, 100, 34), "Volver", "\uF060", false, true, () =>
        {
            if (AlCerrarPrueba != null) AlCerrarPrueba();
            Categoria = Cat.Detalle; if (AlCambiar != null) AlCambiar();
        });
        ZonasAnimadas.Add(new Rectangle(x0 - 4, Arriba - 4, ancho + 8, 420));
        var v = Vivo;
        bool bt = d != null && EsBluetooth != null && EsBluetooth(d.Clave);
        int y = Arriba, gap = 10, w = (ancho - gap * 2) / 3;
        if (!bt)
        {
            var r0 = new Rectangle(x0, y, ancho, 84);
            Panel(g, r0);
            Texto(g, "Conectá el control por Bluetooth para probar el alcance.", FNombre, CTexto, new Rectangle(r0.X + 20, r0.Y + 16, r0.Width - 40, 24), false);
            Texto(g, "Por cable no hay nada que medir: la conexión no se corta.", FSub, CGris, new Rectangle(r0.X + 20, r0.Y + 44, r0.Width - 40, 20), false);
            return;
        }
        bool sinDatos = v == null || v.UltimaLectura == DateTime.MinValue || (DateTime.Now - v.UltimaLectura).TotalSeconds > 2;
        int lps = v == null ? 0 : v.LecturasPorSeg, mejor = v == null ? 0 : Math.Max(1, v.MejorPorSeg);
        int calidad = sinDatos ? 0 : (int)Math.Round(Math.Min(100, lps * 100.0 / mejor));
        string est; Color ce;
        if (sinDatos) { est = "Sin señal"; ce = CRojo; }
        else if (calidad >= 85) { est = "Excelente"; ce = CVerde; }
        else if (calidad >= 60) { est = "Buena"; ce = CVerde; }
        else if (calidad >= 35) { est = "Débil"; ce = CAmarillo; }
        else { est = "Muy débil"; ce = CRojo; }
        Dato(g, new Rectangle(x0, y, w, 84), "Señal", est, sinDatos ? "Acercate a la PC" : calidad + "% de la mejor", ce);
        Dato(g, new Rectangle(x0 + w + gap, y, w, 84), "Lecturas por segundo", sinDatos ? "0" : lps.ToString(), "Mejor: " + (v == null ? 0 : v.MejorPorSeg), CGris);
        int cortes = v == null ? 0 : v.Cortes;
        Dato(g, new Rectangle(x0 + (w + gap) * 2, y, ancho - (w + gap) * 2, 84), "Cortes", cortes.ToString(), cortes == 0 ? "Ninguno" : "Pausas de más de 0,15 s", cortes == 0 ? CVerde : CAmarillo);
        y += 94;

        // Gráfico de los últimos 60 segundos
        var rg = new Rectangle(x0, y, ancho, 230);
        Panel(g, rg);
        Texto(g, "Últimos 60 segundos", FNombre, CTexto, new Rectangle(rg.X + 20, rg.Y + 12, 300, 22), false);
        var area = new Rectangle(rg.X + 20, rg.Y + 46, rg.Width - 40, rg.Height - 76);
        using (var p = new Pen(CGuia) { DashStyle = DashStyle.Dash }) { g.DrawLine(p, area.X, area.Y, area.Right, area.Y); g.DrawLine(p, area.X, area.Y + area.Height / 2, area.Right, area.Y + area.Height / 2); }
        using (var p = new Pen(CBorde)) g.DrawLine(p, area.X, area.Bottom, area.Right, area.Bottom);
        if (v != null && v.PosUltimos > 0)
        {
            int n = Math.Min(60, v.PosUltimos);
            float bwid = area.Width / 60f;
            for (int i = 0; i < n; i++)
            {
                int val = v.Ultimos60[(v.PosUltimos - n + i) % 60];
                float q = Math.Min(1, val / (float)mejor);
                float h = Math.Max(2, area.Height * q);
                Color c = q >= 0.6f ? CVerde : q >= 0.35f ? CAmarillo : CRojo;
                using (var b = new SolidBrush(c)) g.FillRectangle(b, area.X + (60 - n + i) * bwid + 1, area.Bottom - h, bwid - 2, h);
            }
        }
        Texto(g, "Hace 60 s", FSub, CGris, new Rectangle(area.X, area.Bottom + 4, 100, 18), false);
        using (var sf = new StringFormat { Alignment = StringAlignment.Far }) using (var b = new SolidBrush(CGris)) g.DrawString("Ahora", FSub, b, new RectangleF(area.Right - 100, area.Bottom + 3, 100, 18), sf);
        y += 240;

        var ri = new Rectangle(x0, y, ancho, 64);
        Panel(g, ri);
        Texto(g, "Cómo probar", FNombre, CTexto, new Rectangle(ri.X + 20, ri.Y + 10, 200, 22), false);
        Texto(g, "Alejate de a poco. Donde la barra se pone roja o hay cortes, está tu límite.", FSub, CGris, new Rectangle(ri.X + 20, ri.Y + 34, ri.Width - 40, 20), false);
    }

    static Color Mezcla(Color a, Color b, float t)
    {
        t = Math.Max(0, Math.Min(1, t));
        return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
    }

    // Etiqueta a la izquierda y botones de opción a la derecha, todos del mismo ancho
    void FilaChips(Graphics g, Rectangle r, string etiqueta, string[] opciones, int elegido, Action<int> accion)
    {
        MarcarSi(g, r, etiqueta);
        int anchoEtiqueta = etiqueta.Length == 0 ? 0 : etiqueta.Length > 20 ? 170 : 150, gap = 8;   // sin etiqueta: las opciones usan todo el ancho
        Texto(g, etiqueta, FMenu, CTexto, new Rectangle(r.X, r.Y, anchoEtiqueta, r.Height), false);
        int x = r.X + anchoEtiqueta, w = (r.Right - x - gap * (opciones.Length - 1)) / opciones.Length;
        for (int i = 0; i < opciones.Length; i++)
        {
            var bt = new Rectangle(x + i * (w + gap), r.Y, w, r.Height);
            bool sel = elegido == i;
            using (var path = Dibujo.Redondeado(bt, Redondez(bt)))
            {
                using (var b = new SolidBrush(sel ? CAzul : bt.Contains(Mouse) ? CSel : CCaja)) g.FillPath(b, path);
                if (!sel) using (var p = new Pen(CBordeBoton)) g.DrawPath(p, path);
            }
            Texto(g, opciones[i], FSub, sel ? Color.White : CTexto, bt, true);
            int ii = i;
            Zonas.Add(new KeyValuePair<Rectangle, Action>(bt, () => { if (accion != null) accion(ii); }));
        }
    }

    void Panel(Graphics g, Rectangle r) { Superficie(g, r, 12, false); }

    // Botones, pestañas y selectores: redondeo de píldora en estilo PlayStation
    static float Redondez(Rectangle r) { return Claro ? 6 : Math.Min(r.Height, r.Width) / 2f; }

    // Fondo de paneles y tarjetas: en estilo PlayStation, un degradé suave con un brillo arriba
    void Superficie(Graphics g, Rectangle r, float radio, bool resaltada)
    {
        using (var path = Dibujo.Redondeado(r, radio))
        {
            if (Claro)
            {
                using (var b = new SolidBrush(resaltada ? CSel : CTarjeta)) g.FillPath(b, path);
                using (var p = new Pen(resaltada ? CBordeHover : CBorde)) g.DrawPath(p, path);
                return;
            }
            Color arriba = resaltada ? Color.FromArgb(36, 56, 108) : Color.FromArgb(24, 36, 70), abajo = resaltada ? Color.FromArgb(26, 42, 86) : Color.FromArgb(16, 25, 52);
            using (var b = new LinearGradientBrush(new Rectangle(r.X, r.Y - 1, r.Width, r.Height + 2), arriba, abajo, LinearGradientMode.Vertical)) g.FillPath(b, path);
            using (var p = new Pen(resaltada ? Color.FromArgb(120, 150, 215) : Color.FromArgb(40, 58, 104))) g.DrawPath(p, path);
            // Línea de luz en el borde de arriba
            using (var p = new Pen(Color.FromArgb(resaltada ? 70 : 34, 255, 255, 255)))
                g.DrawLine(p, r.X + radio, r.Y + 1, r.Right - radio, r.Y + 1);
        }
    }

    // Fondo de la ventana: azul noche con brillos suaves, como el menú de la PS5
    static void FondoPS(Graphics g, int W, int H)
    {
        using (var b = new LinearGradientBrush(new Rectangle(0, 0, W, H + 1), Color.FromArgb(10, 18, 44), Color.FromArgb(6, 9, 22), LinearGradientMode.Vertical)) g.FillRectangle(b, 0, 0, W, H);
        Brillo(g, new RectangleF(W - 420, -260, 760, 520), Color.FromArgb(70, 0, 112, 235));
        Brillo(g, new RectangleF(AnchoMenu - 200, H - 220, 600, 420), Color.FromArgb(38, 60, 90, 255));
    }

    static void Brillo(Graphics g, RectangleF r, Color c)
    {
        using (var gp = new GraphicsPath())
        {
            gp.AddEllipse(r);
            using (var b = new PathGradientBrush(gp) { CenterColor = c, SurroundColors = new[] { Color.FromArgb(0, c) } }) g.FillPath(b, gp);
        }
    }

    void LineaInterruptor(Graphics g, Rectangle r, string texto, bool activo, Action accion) { LineaInterruptor(g, r, texto, activo, accion, true); }
    void LineaInterruptor(Graphics g, Rectangle r, string texto, bool activo, Action accion, bool linea)
    {
        MarcarSi(g, r, texto);
        if (linea) using (var p = new Pen(CBorde)) g.DrawLine(p, r.X, r.Y, r.Right, r.Y);
        bool hover = r.Contains(Mouse);
        Texto(g, texto, FMenu, CTexto, new Rectangle(r.X, r.Y, r.Width - 60, r.Height), false);
        Interruptor(g, new RectangleF(r.Right - 44, r.Y + (r.Height - 22) / 2f, 44, 22), activo);
        Zonas.Add(new KeyValuePair<Rectangle, Action>(r, accion));
    }

    void Interruptor(Graphics g, RectangleF sw, bool activo)
    {
        using (var path = Dibujo.Redondeado(sw, 11))
        {
            if (activo) using (var b = new SolidBrush(CAzul)) g.FillPath(b, path);
            else using (var p = new Pen(CGris, 1.5f)) g.DrawPath(p, path);
        }
        float d = activo ? 14 : 12;
        float cx = activo ? sw.Right - 11 : sw.X + 11;
        using (var b = new SolidBrush(activo ? Color.White : CGris))
            g.FillEllipse(b, cx - d / 2, sw.Y + 11 - d / 2, d, d);
    }

    // ================= Detalle de un control =================
    public Dispositivo DispositivoDetalle()
    {
        if (ClaveDetalle == null) return null;
        return Datos.Find(x => x.Clave == ClaveDetalle);
    }

    static readonly int[] Colores = { 0xFF0000, 0xFF6A00, 0xFFD000, 0x00FF40, 0x00D0FF, 0x0040FF, 0x8A00FF, 0xFF00A0 };

    void PintarDetalle(Graphics g, int x0, int ancho, Dispositivo d)
    {
        Boton(g, new Rectangle(x0 + ancho - 100, 22, 100, 34), "Volver", "\uF060", false, true, () => { Categoria = Cat.Todos; if (AlCambiar != null) AlCambiar(); });
        if (d != null)
        {
            var dd0 = d;
            bool bt = EsBluetooth != null && EsBluetooth(d.Clave);
            Boton(g, new Rectangle(x0 + ancho - 100 - 8 - 100, 22, 100, 34), "Apagar", "\uF011", false, bt, () => { if (AlApagarControl != null) AlApagarControl(dd0.Clave); });
            Boton(g, new Rectangle(x0 + ancho - 100 - 8 - 100 - 8 - 116, 22, 116, 34), "Encontrar", "\uF601", false, true, () => { if (AlBuscarControl != null) AlBuscarControl(dd0.Clave); });
        }
        if (d == null)
        {
            using (var sf = new StringFormat { Alignment = StringAlignment.Center })
            using (var b = new SolidBrush(CGris))
                g.DrawString("El control se desconectó.\nConectalo de nuevo para ver sus datos.", FVacio, b, new RectangleF(x0, Arriba + 30, ancho, 60), sf);
            return;
        }
        int y = Arriba;

        // --- Tres datos principales ---
        bool propioD, propioC; int sesD, sesC;
        double vD = Historial.Velocidad(d.Clave, false, out propioD, out sesD);
        double vC = Historial.Velocidad(d.Clave, true, out propioC, out sesC);
        int gap = 10, w = (ancho - gap * 3) / 4;
        string estado = d.Lleno ? "Completa" : d.Cargando ? "Cargando" : "En uso";
        Dato(g, new Rectangle(x0, y, w, 84), "Batería", d.Porcentaje + "%", estado, d.Cargando || d.Lleno ? CVerde : CGris);
        var r2 = new Rectangle(x0 + (w + gap), y, w, 84);
        if (d.Lleno) Dato(g, r2, "Carga completa", "Listo", "Podés desconectarlo", CGris);
        else if (d.Cargando) Dato(g, r2, "Completa en", "~" + Historial.Duracion((100 - d.Porcentaje) / vC), propioC ? "Según tus cargas" : "Estimado", CGris);
        else Dato(g, r2, "Tiempo restante", "~" + Historial.Duracion(d.Porcentaje / vD), propioD ? "Según tu uso" : "Estimado", CGris);
        Dato(g, new Rectangle(x0 + (w + gap) * 2, y, w, 84), "Una carga dura", "~" + Historial.Duracion(100 / vD),
            propioD ? "Medido " + sesD + (sesD == 1 ? " vez" : " veces") : "Se ajusta al jugar", CGris);
        string estSalud, desde;
        int salud = Historial.Salud(d.Clave, out estSalud, out desde);
        Color cs = salud < 0 ? CGris : salud >= 90 ? CVerde : salud >= 75 ? CVerde : salud >= 60 ? CAmarillo : CRojo;
        Dato(g, new Rectangle(x0 + (w + gap) * 3, y, ancho - (w + gap) * 3, 84), "Salud", salud < 0 ? "Midiendo" : salud + "%",
            salud < 0 ? "Faltan 2 sesiones" : estSalud, cs);
        y += 94;

        // --- Historial ---
        var rh = new Rectangle(x0, y, ancho, 176);
        Panel(g, rh);
        Texto(g, "Historial de batería", FNombre, CTexto, new Rectangle(rh.X + 20, rh.Y + 12, 250, 24), false);
        string[] rangos = { "24 horas", "7 días" };
        for (int i = 0; i < 2; i++)
        {
            var bt = new Rectangle(rh.Right - 20 - (2 - i) * 92 + (i == 0 ? -6 : 0), rh.Y + 10, 86, 28);
            bool sel = RangoHistorial == i;
            using (var path = Dibujo.Redondeado(bt, Redondez(bt)))
            {
                using (var b = new SolidBrush(sel ? CAzul : bt.Contains(Mouse) ? CSel : CCaja)) g.FillPath(b, path);
                if (!sel) using (var p = new Pen(CBordeBoton)) g.DrawPath(p, path);
            }
            Texto(g, rangos[i], FSub, sel ? Color.White : CTexto, bt, true);
            int ii = i;
            Zonas.Add(new KeyValuePair<Rectangle, Action>(bt, () => { RangoHistorial = ii; if (AlCambiar != null) AlCambiar(); }));
        }
        Grafico(g, new Rectangle(rh.X + 52, rh.Y + 48, rh.Width - 72, rh.Height - 78), d);
        y += 186;

        // --- Luz del control ---
        var rc = new Rectangle(x0, y, ancho, 190);
        Panel(g, rc);
        Texto(g, "Luz del control", FNombre, CTexto, new Rectangle(rc.X + 20, rc.Y + 12, 250, 22), false);
        Texto(g, "Se guarda para este control y se aplica cada vez que se conecta.", FSub, CGris, new Rectangle(rc.X + 20, rc.Y + 34, rc.Width - 40, 20), false);
        int actual = AppBandeja.LeerColor(d.Clave);
        int cy = rc.Y + 62;
        var dd = d;
        int px = rc.X + 20;
        foreach (var op in new[] { new KeyValuePair<int, string>(-1, "Original"), new KeyValuePair<int, string>(-2, "Según batería") })
        {
            var ch = new Rectangle(px, cy, op.Key == -1 ? 84 : 112, 30);
            bool sel = actual == op.Key;
            using (var path = Dibujo.Redondeado(ch, Redondez(ch)))
            {
                using (var b = new SolidBrush(sel ? CAzul : ch.Contains(Mouse) ? CSel : CCaja)) g.FillPath(b, path);
                if (!sel) using (var p = new Pen(CBordeBoton)) g.DrawPath(p, path);
            }
            Texto(g, op.Value, FSub, sel ? Color.White : CTexto, ch, true);
            int val = op.Key;
            Zonas.Add(new KeyValuePair<Rectangle, Action>(ch, () => { if (AlElegirColor != null) AlElegirColor(dd, val); }));
            px = ch.Right + 10;
        }
        px += 6;
        int paso = Math.Max(34, Math.Min(40, (rc.Right - 20 - px + 4) / Colores.Length));
        foreach (int col in Colores)
        {
            var rr = new Rectangle(px, cy + 1, 28, 28);
            bool sel = actual == col, hov = rr.Contains(Mouse);
            if (sel || hov) using (var p = new Pen(sel ? CTexto : CGris, 2.5f)) g.DrawEllipse(p, rr.X - 3, rr.Y - 3, rr.Width + 6, rr.Height + 6);
            using (var b = new SolidBrush(Color.FromArgb(255, (col >> 16) & 255, (col >> 8) & 255, col & 255))) g.FillEllipse(b, rr);
            using (var p = new Pen(Color.FromArgb(70, 0, 0, 0))) g.DrawEllipse(p, rr);
            int cc = col;
            Zonas.Add(new KeyValuePair<Rectangle, Action>(Rectangle.Inflate(rr, 3, 3), () => { if (AlElegirColor != null) AlElegirColor(dd, cc); }));
            px += paso;
        }
        LineaInterruptor(g, new Rectangle(rc.X + 20, rc.Y + 104, rc.Width - 40, 40), "Modo ahorro: luz tenue y luces de jugador apagadas",
            AppBandeja.LeerAhorro(d.Clave), () => { if (AlCambiarAhorro != null) AlCambiarAhorro(dd); });
        LineaAjuste(g, new Rectangle(rc.X + 20, rc.Y + 144, rc.Width - 40, 40), "Lucecitas de jugador: mostrar la batería (1 a 5)", "LedsBateria_" + d.Clave, 0);
        y += 200;

        // --- Prueba del control ---
        // Herramientas: prueba en vivo, botones más usados, cargas y alcance del Bluetooth
        var rt = new Rectangle(x0, y, ancho, AltoFila);
        Panel(g, rt);
        Texto(g, "Herramientas", FNombre, CTexto, new Rectangle(rt.X + 20, rt.Y, 120, rt.Height), false);
        int bw = 92, bx = rt.Right - 20 - bw * 4 - 8 * 3;
        Boton(g, new Rectangle(bx, rt.Y + 17, bw, 34), "Cargas", "\uF0E7", false, true, () => { Categoria = Cat.Cargas; if (AlCambiar != null) AlCambiar(); });
        Boton(g, new Rectangle(bx + (bw + 8), rt.Y + 17, bw, 34), "Alcance", "\uF012", false, true, () => { if (AlAbrirAlcance != null) AlAbrirAlcance(); });
        Boton(g, new Rectangle(bx + (bw + 8) * 2, rt.Y + 17, bw, 34), "Botones", "\uF25A", false, true, () => { Categoria = Cat.Botones; if (AlCambiar != null) AlCambiar(); });
        Boton(g, new Rectangle(bx + (bw + 8) * 3, rt.Y + 17, bw, 34), "Probar", "\uF11B", true, true, AlAbrirPrueba);
    }

    void Dato(Graphics g, Rectangle r, string titulo, string valor, string pie, Color colPie)
    {
        Panel(g, r);
        Texto(g, titulo, FSub, CGris, new Rectangle(r.X + 16, r.Y + 10, r.Width - 24, 18), false);
        Texto(g, valor, FValor, CTexto, new Rectangle(r.X + 16, r.Y + 30, r.Width - 24, 28), false);
        Texto(g, pie, FSub, colPie, new Rectangle(r.X + 16, r.Y + 58, r.Width - 24, 18), false);
    }

    void Grafico(Graphics g, Rectangle r, Dispositivo d)
    {
        // Líneas guía 0 / 50 / 100 %
        using (var p = new Pen(CGuia) { DashStyle = DashStyle.Dash })
            for (int i = 0; i <= 2; i++) { float yy = r.Bottom - r.Height * i / 2f; g.DrawLine(p, r.X, yy, r.Right, yy); }
        for (int i = 0; i <= 2; i++)
        {
            float yy = r.Bottom - r.Height * i / 2f;
            Texto(g, (i * 50) + "%", FSub, CGris, new Rectangle(r.X - 46, (int)yy - 9, 40, 18), false);
        }
        var fin = DateTime.Now;
        var ini = RangoHistorial == 0 ? fin.AddHours(-24) : fin.AddDays(-7);
        Texto(g, RangoHistorial == 0 ? "Hace 24 h" : "Hace 7 días", FSub, CGris, new Rectangle(r.X, r.Bottom + 6, 120, 18), false);
        using (var sf = new StringFormat { Alignment = StringAlignment.Far })
        using (var b = new SolidBrush(CGris)) g.DrawString("Ahora", FSub, b, new RectangleF(r.Right - 100, r.Bottom + 5, 100, 18), sf);

        var l = Historial.De(d.Clave);
        Func<DateTime, float> X = t => r.X + (float)((t - ini).TotalSeconds / (fin - ini).TotalSeconds) * r.Width;
        Func<int, float> Y = pc => r.Bottom - r.Height * Math.Max(0, Math.Min(100, pc)) / 100f;
        bool hay = false;
        Muestra[] copia;
        lock (l) copia = l.ToArray();
        for (int i = 0; i < copia.Length; i++)
        {
            var m = copia[i];
            if (m.E == 3) continue;
            DateTime t1 = i + 1 < copia.Length ? copia[i + 1].T : fin;
            if (t1 < ini) continue;
            DateTime t0 = m.T < ini ? ini : m.T;
            float xa = X(t0), xb = Math.Max(xa + 1, X(t1)), yv = Y(m.P);
            Color c = m.E == 0 ? CAzul : CVerde;
            using (var br = new SolidBrush(Color.FromArgb(40, c))) g.FillRectangle(br, xa, yv, xb - xa, r.Bottom - yv);
            using (var p = new Pen(c, 2.2f)) g.DrawLine(p, xa, yv, xb, yv);
            // Unión vertical con el siguiente punto si sigue conectado
            if (i + 1 < copia.Length && copia[i + 1].E != 3 && copia[i + 1].T >= ini)
                using (var p = new Pen(c, 2.2f)) g.DrawLine(p, xb, yv, xb, Y(copia[i + 1].P));
            hay = true;
        }
        if (!hay)
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            using (var b = new SolidBrush(CGris))
                g.DrawString("Todavía no hay datos de este período.\nSe guardan solos mientras usás el control.", FSub, b, r, sf);
        // Referencias de color
        using (var b = new SolidBrush(CAzul)) g.FillEllipse(b, r.X + r.Width / 2 - 80, r.Bottom + 10, 9, 9);
        Texto(g, "En uso", FSub, CGris, new Rectangle(r.X + r.Width / 2 - 66, r.Bottom + 5, 60, 18), false);
        using (var b = new SolidBrush(CVerde)) g.FillEllipse(b, r.X + r.Width / 2 + 4, r.Bottom + 10, 9, 9);
        Texto(g, "Cargando", FSub, CGris, new Rectangle(r.X + r.Width / 2 + 18, r.Bottom + 5, 80, 18), false);
    }

    // ================= Prueba del control en vivo =================
    void PintarPrueba(Graphics g, int x0, int ancho)
    {
        Boton(g, new Rectangle(x0 + ancho - 110, 22, 110, 34), "Volver", "\uF060", false, true, () =>
        {
            if (AlCerrarPrueba != null) AlCerrarPrueba();
            Categoria = Cat.Detalle; if (AlCambiar != null) AlCambiar();
        });
        ZonasAnimadas.Add(new Rectangle(x0 - 4, Arriba - 4, ancho + 8, 510));
        var v = Vivo;
        bool ok = v != null && v.Recibiendo;
        int y = Arriba;
        int w = (ancho - 10) / 2;
        Palanca(g, new Rectangle(x0, y, w, 190), "Palanca izquierda", ok ? v.LX : 128, ok ? v.LY : 128, ok && (v.B1 & 0x40) != 0, ok);
        Palanca(g, new Rectangle(x0 + w + 10, y, ancho - w - 10, 190), "Palanca derecha", ok ? v.RX : 128, ok ? v.RY : 128, ok && (v.B1 & 0x80) != 0, ok);
        y += 200;

        // Gatillos
        var rg = new Rectangle(x0, y, ancho, 74);
        Panel(g, rg);
        Texto(g, "Gatillos", FNombre, CTexto, new Rectangle(rg.X + 20, rg.Y + 10, 200, 22), false);
        {
            var zr = new Rectangle(rg.Right - 20 - 190, rg.Y + 6, 190, 30);
            Texto(g, "Resistencia adaptativa", FSub, CTexto, new Rectangle(zr.X, zr.Y, 140, zr.Height), false);
            Interruptor(g, new RectangleF(zr.Right - 44, zr.Y + 4, 44, 22), GatillosActivos);
            Zonas.Add(new KeyValuePair<Rectangle, Action>(zr, AlGatillos));
        }
        int wb = (ancho - 40 - 20) / 2;
        Gatillo(g, new Rectangle(rg.X + 20, rg.Y + 40, wb, 22), "L2", ok ? v.L2 : 0);
        Gatillo(g, new Rectangle(rg.X + 40 + wb, rg.Y + 40, wb, 22), "R2", ok ? v.R2 : 0);
        y += 84;

        // Botones
        var rb = new Rectangle(x0, y, ancho, 120);
        Panel(g, rb);
        Texto(g, ok ? "Botones" : "Botones (esperando datos...)", FNombre, ok ? CTexto : CGris, new Rectangle(rb.X + 20, rb.Y + 10, 260, 22), false);
        Boton(g, new Rectangle(rb.Right - 20 - 120, rb.Y + 6, 120, 28), "Vibrar derecha", false, true, () => { if (AlVibrar != null) AlVibrar(1); });
        Boton(g, new Rectangle(rb.Right - 20 - 120 - 8 - 120, rb.Y + 6, 120, 28), "Vibrar izquierda", false, true, () => { if (AlVibrar != null) AlVibrar(0); });
        int hat = ok ? v.B0 & 0x0F : 8, b0 = ok ? v.B0 : 0, b1 = ok ? v.B1 : 0, b2 = ok ? v.B2 : 0;
        var nombres = new[] { "↑", "↓", "←", "→", "△", "○", "✕", "□", "L1", "R1", "L3", "R3", "Create", "Options", "PS", "Panel", "Mute", "L2", };
        var activos = new[] {
            hat == 7 || hat == 0 || hat == 1, hat == 3 || hat == 4 || hat == 5, hat == 5 || hat == 6 || hat == 7, hat == 1 || hat == 2 || hat == 3,
            (b0 & 0x80) != 0, (b0 & 0x40) != 0, (b0 & 0x20) != 0, (b0 & 0x10) != 0,
            (b1 & 0x01) != 0, (b1 & 0x02) != 0, (b1 & 0x40) != 0, (b1 & 0x80) != 0,
            (b1 & 0x10) != 0, (b1 & 0x20) != 0, (b2 & 0x01) != 0, (b2 & 0x02) != 0, (b2 & 0x04) != 0, false };
        int porFila = 9, bw = (ancho - 40 - (porFila - 1) * 6) / porFila;
        for (int i = 0; i < 17; i++)
        {
            int fila = i / porFila, col = i % porFila;
            var br = new Rectangle(rb.X + 20 + col * (bw + 6), rb.Y + 42 + fila * 37, bw, 31);
            using (var path = Dibujo.Redondeado(br, Redondez(br)))
            {
                using (var b = new SolidBrush(activos[i] ? CAzul : CCaja)) g.FillPath(b, path);
                if (!activos[i]) using (var p = new Pen(CBordeBoton)) g.DrawPath(p, path);
            }
            Texto(g, nombres[i], i < 8 ? FNombre : FSub, activos[i] ? Color.White : CTexto, br, true);
        }
        y += 130;

        // Latencia: cada cuánto llega una lectura nueva del control
        var rl = new Rectangle(x0, y, ancho, 74);
        Panel(g, rl);
        Texto(g, "Latencia de la conexión", FNombre, CTexto, new Rectangle(rl.X + 20, rl.Y + 12, 260, 22), false);
        string expl = "Cada cuánto llega una lectura. Menos es mejor.";
        Texto(g, expl, FSub, CGris, new Rectangle(rl.X + 20, rl.Y + 38, rl.Width - 220, 20), false);
        string val = "–", sub = "Midiendo...";
        Color cl = CGris;
        if (ok && v.IntervaloMs > 0)
        {
            val = v.IntervaloMs.ToString("0.0") + " ms";
            sub = (v.PorBluetooth ? "Bluetooth" : "Cable") + " · " + Math.Round(1000 / v.IntervaloMs) + " lecturas/s";
            cl = v.IntervaloMs <= 5 ? CVerde : v.IntervaloMs <= 10 ? CAmarillo : CRojo;
        }
        using (var sf = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center })
        {
            using (var b = new SolidBrush(cl)) g.DrawString(val, FPorcGrande, b, new RectangleF(rl.Right - 200, rl.Y + 8, 180, 30), sf);
            using (var b = new SolidBrush(CGris)) g.DrawString(sub, FSub, b, new RectangleF(rl.Right - 220, rl.Y + 40, 200, 20), sf);
        }
    }

    void Palanca(Graphics g, Rectangle r, string titulo, int x, int y, bool presionada, bool ok)
    {
        Panel(g, r);
        Texto(g, titulo, FNombre, CTexto, new Rectangle(r.X + 16, r.Y + 10, r.Width - 32, 22), false);
        float rad = 50, cx = r.X + 16 + rad + 4, cy = r.Y + 44 + rad + 4;
        using (var b = new SolidBrush(CCaja)) g.FillEllipse(b, cx - rad, cy - rad, rad * 2, rad * 2);
        using (var p = new Pen(CBordeBoton)) g.DrawEllipse(p, cx - rad, cy - rad, rad * 2, rad * 2);
        using (var p = new Pen(CBordeBoton) { DashStyle = DashStyle.Dot }) { g.DrawLine(p, cx - rad, cy, cx + rad, cy); g.DrawLine(p, cx, cy - rad, cx, cy + rad); }
        float zm = rad * 0.08f;
        using (var p = new Pen(Color.FromArgb(120, CVerde))) g.DrawEllipse(p, cx - zm, cy - zm, zm * 2, zm * 2);
        float dx = (x - 127.5f) / 127.5f, dy = (y - 127.5f) / 127.5f;
        double mag = Math.Min(1, Math.Sqrt(dx * dx + dy * dy));
        float px = cx + dx * rad, py = cy + dy * rad;
        using (var b = new SolidBrush(presionada ? CTexto : CAzul)) g.FillEllipse(b, px - 8, py - 8, 16, 16);

        int tx = (int)(cx + rad + 20), tw = r.Right - 12 - tx;
        Texto(g, "Desplazamiento", FSub, CGris, new Rectangle(tx, r.Y + 52, tw, 18), false);
        Texto(g, ok ? (int)Math.Round(mag * 100) + "%" : "–", FPorcGrande, CTexto, new Rectangle(tx, r.Y + 72, tw, 28), false);
        string est; Color c;
        if (!ok) { est = "Sin datos"; c = CGris; }
        else if (mag > 0.35) { est = "En movimiento"; c = CGris; }
        else if (mag > 0.12) { est = "Drift"; c = CRojo; }
        else if (mag > 0.06) { est = "Drift leve"; c = CAmarillo; }
        else { est = "Sin drift"; c = CVerde; }
        Texto(g, est, FNombre, c, new Rectangle(tx, r.Y + 104, tw, 22), false);
        Texto(g, "Soltala para medir", FSub, CGris, new Rectangle(tx, r.Y + 128, tw, 18), false);
    }

    void Gatillo(Graphics g, Rectangle r, string nombre, int valor)
    {
        Texto(g, nombre, FNombre, CTexto, new Rectangle(r.X, r.Y, 30, r.Height), false);
        var pista = new RectangleF(r.X + 34, r.Y + 7, r.Width - 34 - 48, 8);
        using (var path = Dibujo.Redondeado(pista, 4)) using (var b = new SolidBrush(CPista)) g.FillPath(b, path);
        float w = pista.Width * valor / 255f;
        if (w > 1) using (var path = Dibujo.Redondeado(new RectangleF(pista.X, pista.Y, w, pista.Height), 4)) using (var b = new SolidBrush(CAzul)) g.FillPath(b, path);
        using (var sf = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center })
        using (var b = new SolidBrush(CTexto)) g.DrawString((int)Math.Round(valor * 100 / 255.0) + "%", FSub, b, new RectangleF(r.Right - 46, r.Y, 46, r.Height), sf);
    }

    void FilaBoton(Graphics g, Rectangle r, string titulo, string desc, string boton, Action accion)
    {
        MarcarSi(g, Rectangle.Inflate(r, -6, -2), titulo);
        using (var path = Dibujo.Redondeado(r, 8))
        {
            using (var b = new SolidBrush(CTarjeta)) g.FillPath(b, path);
            using (var p = new Pen(CBorde)) g.DrawPath(p, path);
        }
        Texto(g, titulo, FNombre, CTexto, new Rectangle(r.X + 20, r.Y + 13, r.Width - 150, 22), false);
        Texto(g, desc, FSub, CGris, new Rectangle(r.X + 20, r.Y + 36, r.Width - 150, 20), false);
        Boton(g, new Rectangle(r.Right - 20 - 110, r.Y + (r.Height - 34) / 2, 110, 34), boton, true, true, accion);
    }

    // Botón propio: principal (azul) o secundario (con borde)
    void Boton(Graphics g, Rectangle bt, string texto, bool principal, bool habilitado, Action accion) { Boton(g, bt, texto, null, principal, habilitado, accion); }

    // Botón con ícono opcional a la izquierda del texto
    void Boton(Graphics g, Rectangle bt, string texto, string icono, bool principal, bool habilitado, Action accion)
    {
        bool hover = habilitado && bt.Contains(Mouse);
        float radio = Claro ? 6 : bt.Height / 2f;   // estilo PlayStation: botones redondeados tipo píldora
        using (var path = Dibujo.Redondeado(bt, radio))
        {
            if (principal)
            {
                if (!habilitado) using (var b = new SolidBrush(Claro ? Color.FromArgb(62, 72, 92) : Color.FromArgb(30, 44, 80))) g.FillPath(b, path);
                else if (Claro) using (var b = new SolidBrush(hover ? Color.FromArgb(100, 160, 250) : CAzul)) g.FillPath(b, path);
                else
                {
                    using (var b = new LinearGradientBrush(new Rectangle(bt.X, bt.Y - 1, bt.Width, bt.Height + 2), hover ? Color.FromArgb(40, 150, 255) : Color.FromArgb(18, 128, 250), Color.FromArgb(0, 92, 210), LinearGradientMode.Vertical)) g.FillPath(b, path);
                    if (hover) using (var p = new Pen(Color.FromArgb(200, 255, 255, 255), 1.5f)) g.DrawPath(p, path);
                }
            }
            else
            {
                if (!Claro && hover)
                {
                    // Al pasar el mouse: se pone blanco, como el foco del menú de la PS5
                    using (var b = new SolidBrush(Color.FromArgb(240, 245, 250, 255))) g.FillPath(b, path);
                }
                else
                {
                    using (var b = new SolidBrush(hover ? CSel : Claro ? CTarjeta : Color.FromArgb(22, 34, 66))) g.FillPath(b, path);
                    using (var p = new Pen(CBordeBoton)) g.DrawPath(p, path);
                }
            }
        }
        Color ct = !habilitado ? CGris : principal ? Color.White : (!Claro && hover) ? Color.FromArgb(10, 16, 36) : CTexto;
        if (icono == null) Texto(g, texto, FBoton, ct, bt, true);
        else
        {
            float tw = g.MeasureString(texto, FBoton).Width;
            float total = 16 + 6 + tw, x = bt.X + (bt.Width - total) / 2;
            Iconos.Dibujar(g, icono, 13, ct, new RectangleF(x, bt.Y, 16, bt.Height));
            Texto(g, texto, FBoton, ct, new Rectangle((int)(x + 20), bt.Y, (int)Math.Ceiling(tw) + 6, bt.Height), false);
        }
        if (habilitado && accion != null) Zonas.Add(new KeyValuePair<Rectangle, Action>(bt, accion));
    }

    void PintarAgregar(Graphics g, int x0, int ancho)
    {
        Boton(g, new Rectangle(x0 + ancho - 140, 22, 140, 34), "Abrir en Windows", false, true, AlAbrirBT);
        PildoraBT(g, new Rectangle(x0 + ancho - 140 - 10 - AnchoPildora, 22, AnchoPildora, 34));

        // Instrucciones + botón Buscar
        int y = Arriba, altoInfo = 96;
        var r = new Rectangle(x0, y, ancho, altoInfo);
        using (var path = Dibujo.Redondeado(r, 8))
        {
            using (var b = new SolidBrush(CTarjeta)) g.FillPath(b, path);
            using (var p = new Pen(CBorde)) g.DrawPath(p, path);
        }
        int anchoTxt = ancho - 40 - 130;
        Texto(g, "Poné el dispositivo en modo de emparejamiento", FNombre, CTexto, new Rectangle(r.X + 20, r.Y + 14, anchoTxt, 22), false);
        Texto(g, "DualSense: mantené PS + Create hasta que la luz parpadee.", FSub, CGris, new Rectangle(r.X + 20, r.Y + 40, anchoTxt, 20), false);
        Texto(g, "Otros aparatos: usá su botón de Bluetooth (mirá su manual).", FSub, CGris, new Rectangle(r.X + 20, r.Y + 62, anchoTxt, 20), false);
        Boton(g, new Rectangle(r.Right - 20 - 120, r.Y + (altoInfo - 36) / 2, 120, 36), Buscando ? "Buscando..." : "Buscar", true, !Buscando, AlBuscar);

        y += altoInfo + 22;
        string msj = null;
        if (Buscando && Encontrados.Count == 0) msj = "Buscando dispositivos cercanos. Puede tardar unos 10 segundos...";
        else if (!Buscando && Emparejar.SinBluetooth) msj = "No se encontró Bluetooth en esta PC, o está apagado.";
        else if (!Buscando && BuscoUnaVez && Encontrados.Count == 0) msj = "No se encontraron dispositivos. Verificá que esté en modo de emparejamiento y volvé a buscar.";
        else if (!BuscoUnaVez) msj = "Tocá Buscar para ver los dispositivos cercanos.";
        if (msj != null)
        {
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Near })
            using (var b = new SolidBrush(CGris))
                g.DrawString(msj, FVacio, b, new RectangleF(x0, y + 10, ancho, 60), sf);
            return;
        }
        foreach (var e in Encontrados.ToArray())
        {
            var t = new Rectangle(x0, y, ancho, AltoFila);
            using (var path = Dibujo.Redondeado(t, 8))
            {
                using (var b = new SolidBrush(CTarjeta)) g.FillPath(b, path);
                using (var p = new Pen(CBorde)) g.DrawPath(p, path);
            }
            var caja = new Rectangle(t.X + 14, t.Y + (t.Height - 40) / 2, 40, 40);
            using (var path = Dibujo.Redondeado(caja, 7)) using (var b = new SolidBrush(CCaja)) g.FillPath(b, path);
            Iconos.Dibujar(g, Glifos[e.Categoria], 18, CTexto, caja);
            int xt = caja.Right + 14, at = ancho - (xt - x0) - 20 - 140 - 16;
            Color col = e.Estado == 2 ? CVerde : e.Estado == 3 ? CRojo : CGris;
            Texto(g, e.Nombre, FNombre, CTexto, new Rectangle(xt, t.Y + 13, at, 22), false);
            Texto(g, Tipos[e.Categoria] + " · " + e.Detalle, FSub, col, new Rectangle(xt, t.Y + 36, at, 20), false);
            var bt = new Rectangle(t.Right - 20 - 140, t.Y + (t.Height - 34) / 2, 140, 34);
            var ee = e;
            if (e.Estado == 2) Texto(g, "Conectado", FNombre, CVerde, bt, true);
            else Boton(g, bt, e.Estado == 1 ? "Conectando..." : e.Estado == 3 ? "Reintentar" : "Conectar", true, e.Estado != 1,
                () => { if (AlConectar != null) AlConectar(ee); });
            y += AltoFila + Separacion;
        }
    }

    void FilaConfig(Graphics g, Rectangle r, string titulo, string desc, bool activo, Action accion)
    {
        using (var path = Dibujo.Redondeado(r, 8))
        {
            using (var b = new SolidBrush(r.Contains(Mouse) ? CSel : CTarjeta)) g.FillPath(b, path);
            using (var p = new Pen(CBorde)) g.DrawPath(p, path);
        }
        Texto(g, titulo, FNombre, CTexto, new Rectangle(r.X + 20, r.Y + 13, r.Width - 110, 22), false);
        Texto(g, desc, FSub, CGris, new Rectangle(r.X + 20, r.Y + 36, r.Width - 110, 20), false);

        // Interruptor propio
        var sw = new RectangleF(r.Right - 20 - 44, r.Y + (r.Height - 22) / 2f, 44, 22);
        using (var path = Dibujo.Redondeado(sw, 11))
        {
            if (activo) using (var b = new SolidBrush(CAzul)) g.FillPath(b, path);
            else using (var p = new Pen(CGris, 1.5f)) g.DrawPath(p, path);
        }
        float d = activo ? 14 : 12;
        float cx = activo ? sw.Right - 11 : sw.X + 11;
        using (var b = new SolidBrush(activo ? Color.White : CGris))
            g.FillEllipse(b, cx - d / 2, sw.Y + 11 - d / 2, d, d);
        Zonas.Add(new KeyValuePair<Rectangle, Action>(r, accion));
    }

    static void Texto(Graphics g, string s, Font f, Color c, Rectangle r, bool centrado)
    {
        var fl = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine
                 | (centrado ? TextFormatFlags.HorizontalCenter : TextFormatFlags.Left) | TextFormatFlags.NoPadding;
        TextRenderer.DrawText(g, s, f, r, c, fl);
    }
}

class Ventana : Form
{
    readonly Interfaz ui = new Interfaz();
    readonly AppBandeja app;

    public void MostrarNovedades()
    {
        ui.Categoria = Cat.Config; ui.PestanaConfig = 5; ui.VersionNotas = 0; ui.NotasDesde = 0;
        AjustarAlto(); ui.Mouse = new Point(-1, -1); Invalidate();
    }

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int val, int size);

    public Ventana(AppBandeja app)
    {
        this.app = app;
        Text = "Batería de dispositivos";
        StartPosition = FormStartPosition.Manual;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;

        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        AutoScaleMode = AutoScaleMode.None;
        try
        {
            // Ícono de la ventana: el de la carpeta "Íconos" si está, si no el que trae el programa
            string ico = System.IO.Path.Combine(Juegos.CarpetaIconos, "BateriaDualSense.ico");
            Icon = System.IO.File.Exists(ico) ? new Icon(ico) : Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        }
        catch { try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { } }
        ClientSize = Escalar(new Size(820, 470));

        ui.Inicio = AppBandeja.InicioActivado();
        ui.Aviso = AppBandeja.AvisoActivado();
        ui.Completo = AppBandeja.CompletoActivado();
        ui.AlCambiarCompleto = () => { app.CambiarCompleto(); ui.Completo = AppBandeja.CompletoActivado(); Invalidate(); };
        ui.AlCambiar = () =>
        {
            if (ui.Categoria != Cat.Prueba && ui.Categoria != Cat.Alcance) DetenerPrueba();   // la lectura en vivo solo corre en la prueba y el alcance
            AjustarAlto(); RevisarAnimacion(); Invalidate();
        };
        ui.AlCambiarInicio = () => { app.CambiarInicio(); ui.Inicio = AppBandeja.InicioActivado(); Invalidate(); };
        ui.AlProbar = () => app.ProbarAviso();
        ui.Prolongado = AppBandeja.ProlongadoActivado();
        ui.AlCambiarProlongado = () => { app.CambiarProlongado(); ui.Prolongado = AppBandeja.ProlongadoActivado(); Invalidate(); };
        ui.AlElegirColor = (d, rgb) => { AppBandeja.GuardarColor(d.Clave, rgb); app.ReaplicarLuz(d.Clave); Invalidate(); };
        ui.AlCambiarAhorro = d => { AppBandeja.GuardarAhorro(d.Clave, !AppBandeja.LeerAhorro(d.Clave)); app.ReaplicarLuz(d.Clave); Invalidate(); };
        ui.Atajo = AppBandeja.AtajoActivado();
        ui.AlCambiarAtajo = () => { app.CambiarAtajo(); ui.Atajo = AppBandeja.AtajoActivado(); Invalidate(); };
        ui.Tema = AppBandeja.LeerTema();
        ui.AlElegirTema = i => { AppBandeja.GuardarTema(i); ui.Tema = i; AplicarTema(); };
        AplicarTema();
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += CambioDeWindows;
        ui.Vivo = vivo;
        ui.AlAbrirPrueba = () =>
        {
            var d = ui.DispositivoDetalle();
            if (d == null) return;
            vivo.Iniciar(d.Ruta);
            ui.Categoria = Cat.Prueba;
            AjustarAlto(); RevisarAnimacion(); Invalidate();
        };
        ui.AlCerrarPrueba = () => DetenerPrueba();
        ui.AlAbrirAlcance = () =>
        {
            var d = ui.DispositivoDetalle();
            if (d == null) return;
            vivo.Iniciar(d.Ruta);
            ui.Categoria = Cat.Alcance;
            AjustarAlto(); RevisarAnimacion(); Invalidate();
        };
        ui.EsBluetooth = clave => app.EsBluetooth(clave);
        ui.AlBuscarControl = clave => app.Buscar(clave);
        ui.AlCambiarBT = encender => RadioBT.Poner(encender);
        ui.AlAlternarCartel = () => { app.AlternarCartel(); Invalidate(); };
        ui.CartelVisible = () => app.CartelVisible;
        ui.AlOpcion = (d, op) =>
        {
            if (op == 2) { ui.ClaveDetalle = d.Clave; ui.Categoria = Cat.Detalle; AjustarAlto(); Invalidate(); return; }
            app.Operar(d, op);
        };
        RadioBT.Cambio += () => { try { if (IsHandleCreated && !IsDisposed) BeginInvoke((Action)Invalidate); } catch { } };
        VisibleChanged += (s, e) => { if (Visible) RadioBT.Consultar(); };
        Activated += (s, e) => RadioBT.Consultar();
        ui.AlApagarControl = clave => { app.ApagarControl(clave); ui.Categoria = Cat.Todos; AjustarAlto(); Invalidate(); };
        ui.AlCambiarAjuste = dato =>
        {
            if (dato == "§") { app.ReaplicarTodas(); Invalidate(); return; }   // cambió el horario del modo noche
            if (dato == "¤") { app.RefrescarIcono(); Invalidate(); return; }   // cambiaron los colores del ícono
            var p = dato.Split('|');
            int pred = int.Parse(p[1]);
            AppBandeja.GuardarInt(p[0], AppBandeja.LeerInt(p[0], pred) != 0 ? 0 : 1);
            if (p[0] == "Microfono" || p[0] == "AtajosControl" || p[0] == "ContarBotones" || p[0] == "PanelRapido") app.RevisarModoMicrofono();
            if (p[0] == "Noche" || p[0].StartsWith("LedsBateria_")) app.ReaplicarTodas();
            Invalidate();
        };
        ui.AlVibrar = lado =>
        {
            var d = ui.DispositivoDetalle(); if (d == null) return;
            string ruta = d.Ruta;
            new System.Threading.Thread(() => { try { DualSense.Vibrar(ruta, lado == 0 ? 255 : 0, lado == 1 ? 255 : 0); System.Threading.Thread.Sleep(800); DualSense.Vibrar(ruta, 0, 0); } catch { } }) { IsBackground = true }.Start();
        };
        ui.AlGatillos = () =>
        {
            var d = ui.DispositivoDetalle(); if (d == null) return;
            ui.GatillosActivos = !ui.GatillosActivos;
            bool si = ui.GatillosActivos; string ruta = d.Ruta;
            Task.Factory.StartNew(() => { try { DualSense.Gatillos(ruta, si); } catch { } });
            Invalidate();
        };
        ui.AlCambioLuzJuego = () => { app.ReaplicarTodas(); Invalidate(); };
        ui.AlCambioGatilloJuego = () => { app.ReaplicarGatillos(); Invalidate(); };
        ui.AlUsarPerfil = i => app.UsarPerfil(i);
        ui.AlBuscarActualizacion = () => { app.BuscarActualizacion(true); Invalidate(); };
        ui.AlActualizar = () => app.InstalarActualizacion();
        ui.AlRenombrar = (i, rect) => EditarNombre(i, rect);
        ui.AlGuardarCopia = () =>
        {
            using (var dlg = new SaveFileDialog { Filter = "Copia de Batería DualSense (*.bdcopia)|*.bdcopia", FileName = "BateriaDualSense copia " + DateTime.Now.ToString("yyyy-MM-dd") + ".bdcopia" })
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    try { Copia.Guardar(dlg.FileName); ui.EstadoCopia = "Copia guardada: " + System.IO.Path.GetFileName(dlg.FileName); }
                    catch { ui.EstadoCopia = "No se pudo guardar la copia."; }
                }
            Invalidate();
        };
        ui.AlRestaurarCopia = () =>
        {
            using (var dlg = new OpenFileDialog { Filter = "Copia de Batería DualSense (*.bdcopia)|*.bdcopia" })
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    bool ok = false;
                    try { ok = Copia.Restaurar(dlg.FileName); } catch { }
                    ui.EstadoCopia = ok ? "Copia restaurada correctamente." : "No se pudo restaurar: el archivo no es una copia válida.";
                    if (ok)
                    {
                        ui.Inicio = AppBandeja.InicioActivado(); ui.Aviso = AppBandeja.AvisoActivado(); ui.Completo = AppBandeja.CompletoActivado();
                        ui.Prolongado = AppBandeja.ProlongadoActivado(); ui.Animacion = AppBandeja.LeerAnimacion(); ui.Tema = AppBandeja.LeerTema();
                        ui.Atajo = AppBandeja.AtajoActivado();
                        AplicarTema(); app.ReaplicarTodas(); app.RevisarModoMicrofono(); app.Actualizar();
                    }
                }
            Invalidate();
        };
        ui.Animacion = AppBandeja.LeerAnimacion();
        ui.AlElegirAnimacion = i => { AppBandeja.GuardarAnimacion(i); ui.Animacion = i; app.RefrescarIcono(); RevisarAnimacion(); Invalidate(); };
        animador.Interval = 33; // ~30 cuadros por segundo, solo mientras se ve la animación
        animador.Tick += (s, e) =>
        {
            if (!(ui.HayAnimacion() || ui.Categoria == Cat.Prueba || ui.Categoria == Cat.Botones || ui.Categoria == Cat.Alcance) || WindowState == FormWindowState.Minimized) { animador.Stop(); Invalidate(); return; }
            if (ui.Categoria == Cat.Botones || ui.Categoria == Cat.Alcance) { if (++cuadrosBotones % 15 == 0) Invalidate(); return; }   // se refresca 2 veces por segundo
            ui.Tiempo = (float)reloj.Elapsed.TotalSeconds;
            float k = Escala;
            foreach (var z in ui.ZonasAnimadas)
                Invalidate(new Rectangle((int)(z.X * k), (int)(z.Y * k), (int)(z.Width * k) + 2, (int)(z.Height * k) + 2));
        };
        ui.AlAbrirBT = () => Emparejar.AbrirBluetoothDeWindows();
        var hiloUI = TaskScheduler.FromCurrentSynchronizationContext();
        ui.AlBuscar = () =>
        {
            if (ui.Buscando) return;
            ui.Buscando = true; ui.BuscoUnaVez = true; ui.Encontrados = new List<Encontrado>();
            Invalidate();
            Task.Factory.StartNew(() => Emparejar.Buscar()).ContinueWith(t =>
            {
                ui.Buscando = false;
                ui.Encontrados = t.IsFaulted ? new List<Encontrado>() : t.Result;
                if (!IsDisposed) { AjustarAlto(); Invalidate(); }
            }, hiloUI);
        };
        ui.AlConectar = enc =>
        {
            enc.Estado = 1; enc.Detalle = "Si Windows pide confirmar, aceptá";
            Invalidate();
            IntPtr hw = Handle;
            Task.Factory.StartNew(() => { try { return Emparejar.Conectar(enc, hw); } catch { return false; } }).ContinueWith(t =>
            {
                bool ok = !t.IsFaulted && t.Result;
                enc.Estado = ok ? 2 : 3;
                enc.Detalle = ok ? "Conectado correctamente" : "No se pudo conectar. Probá de nuevo";
                if (!IsDisposed) Invalidate();
                app.Actualizar();
            }, hiloUI);
        };
        ui.AlCambiarAviso = () => { app.CambiarAviso(); ui.Aviso = AppBandeja.AvisoActivado(); Invalidate(); };
    }

    float esc;
    float Escala { get { if (esc <= 0) using (var g = CreateGraphics()) esc = g.DpiX / 96f; return esc; } }
    Size Escalar(Size s) { float e = Escala; return new Size((int)(s.Width * e), (int)(s.Height * e)); }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        BarraTitulo();
    }

    // Centrar en la pantalla donde está el mouse (la que estás usando)
    // Si quedó (aunque sea en parte) fuera de la pantalla, la trae de vuelta adentro
    void MantenerEnPantalla()
    {
        if (WindowState != FormWindowState.Normal) return;
        var area = Screen.FromControl(this).WorkingArea;
        int x = Math.Max(area.Left, Math.Min(Left, area.Right - Width));
        int y = Math.Max(area.Top, Math.Min(Top, area.Bottom - Height));
        if (x != Left || y != Top) Location = new Point(x, y);
    }

    FormWindowState estadoAnterior = FormWindowState.Normal;

    public void Centrar()
    {
        if (WindowState == FormWindowState.Minimized) return;
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + Math.Max(0, (area.Height - Height) / 2));
    }

    readonly System.Windows.Forms.Timer animador = new System.Windows.Forms.Timer();
    readonly DualSense.EnVivo vivo = new DualSense.EnVivo();
    int cuadrosBotones;
    bool resaltadoPendiente;
    readonly System.Diagnostics.Stopwatch reloj = System.Diagnostics.Stopwatch.StartNew();

    void RevisarAnimacion()
    {
        bool necesita = ui.HayAnimacion() || ui.Categoria == Cat.Prueba || ui.Categoria == Cat.Botones || ui.Categoria == Cat.Alcance;
        if (necesita && WindowState != FormWindowState.Minimized) { if (!animador.Enabled) animador.Start(); }
        else animador.Stop();
    }

    // ---- Buscador de Configuración: recuadro real para escribir, sobre la caja dibujada ----
    TextBox buscador;
    Font fuenteCajas, fuenteError;
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, string l);
    void UbicarBuscador()
    {
        bool ver = ui.Categoria == Cat.Config && ui.CajaBusqueda.Width > 0;
        if (!ver) { if (buscador != null && buscador.Visible) buscador.Visible = false; return; }
        float k = Escala;
        if (buscador == null)
        {
            buscador = new TextBox { BorderStyle = BorderStyle.None, MaxLength = 40 };
            buscador.TextChanged += (s, e) =>
            {
                ui.Busqueda = buscador.Text.Trim();
                // Solo crece: así la ventana no da saltos mientras escribís
                AjustarAlto(); Invalidate();
            };
            buscador.KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) { buscador.Text = ""; e.SuppressKeyPress = true; } };
            Controls.Add(buscador);
            ui.AlLimpiarBusqueda = () => { buscador.Text = ""; ActiveControl = null; };
        }
        if (fuenteCajas == null) fuenteCajas = new Font("Segoe UI", 13.5f * k, FontStyle.Regular, GraphicsUnit.Pixel);   // una sola vez
        if (buscador.Font != fuenteCajas) buscador.Font = fuenteCajas;
        var fondoCaja = Interfaz.Claro ? Color.White : Color.FromArgb(43, 43, 47);
        var letraCaja = Interfaz.Claro ? Color.FromArgb(24, 24, 30) : Color.FromArgb(240, 240, 242);
        if (buscador.BackColor != fondoCaja) buscador.BackColor = fondoCaja;
        if (buscador.ForeColor != letraCaja) buscador.ForeColor = letraCaja;
        var c = ui.CajaBusqueda;
        int alto = buscador.PreferredHeight;
        var nuevo = new Rectangle((int)((c.X + 34) * k), (int)((c.Y + c.Height / 2f) * k - alto / 2f), (int)((c.Width - 44) * k), alto);
        if (buscador.Bounds != nuevo) buscador.Bounds = nuevo;
        if (!buscador.Visible) { buscador.Visible = true; try { SendMessage(buscador.Handle, 0x1501, (IntPtr)1, "Buscar opción…"); } catch { } }
    }

    // Recuadro para escribir el nombre de un perfil (se dibuja con los colores de la app)
    TextBox editor; int editorPerfil = -1;
    void EditarNombre(int i, Rectangle r)
    {
        float k = Escala;
        if (editor == null)
        {
            editor = new TextBox { BorderStyle = BorderStyle.None, MaxLength = 24 };
            editor.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; CerrarEditor(true); }
                else if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; CerrarEditor(false); }
            };
            editor.LostFocus += (s, e) => CerrarEditor(true);
            Controls.Add(editor);
        }
        var l = AppBandeja.LeerPerfiles();
        if (i < 0 || i >= l.Count) return;
        editorPerfil = i;
        if (fuenteCajas == null) fuenteCajas = new Font("Segoe UI", 13.5f * k, FontStyle.Regular, GraphicsUnit.Pixel);
        if (editor.Font != fuenteCajas) editor.Font = fuenteCajas;
        editor.BackColor = Interfaz.Claro ? Color.White : Color.FromArgb(43, 43, 47);
        editor.ForeColor = Interfaz.Claro ? Color.FromArgb(24, 24, 30) : Color.FromArgb(240, 240, 242);
        editor.Text = l[i].Nombre;
        int alto = editor.PreferredHeight;
        editor.Bounds = new Rectangle((int)((r.X + 10) * k), (int)((r.Y + r.Height / 2f) * k - alto / 2f), (int)((r.Width - 20) * k), alto);
        editor.Visible = true;
        editor.Focus();
        editor.SelectAll();
    }

    void CerrarEditor(bool guardar)
    {
        if (editor == null || !editor.Visible) return;
        if (guardar && editorPerfil >= 0)
        {
            var l = AppBandeja.LeerPerfiles();
            string n = editor.Text.Trim();
            if (editorPerfil < l.Count && n.Length > 0) { l[editorPerfil].Nombre = n; AppBandeja.GuardarPerfiles(l); }
        }
        editorPerfil = -1;
        editor.Visible = false;
        Invalidate();
    }

    void DetenerPrueba()
    {
        vivo.Detener();
        if (ui.GatillosActivos)
        {
            ui.GatillosActivos = false;
            var d = ui.DispositivoDetalle();
            if (d != null) { string r = d.Ruta; Task.Factory.StartNew(() => { try { DualSense.Gatillos(r, false); } catch { } }); }
        }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        RevisarAnimacion();
        // Al volver de minimizada: ajustar el alto a lo que hay ahora y asegurarse de que se vea entera
        if (estadoAnterior == FormWindowState.Minimized && WindowState == FormWindowState.Normal)
        {
            try { AjustarAlto(); MantenerEnPantalla(); } catch (Exception ex) { Registro.Error("Restaurar ventana", ex); }
        }
        estadoAnterior = WindowState;
    }
    // ---- Tema claro / oscuro ----
    void AplicarTema()
    {
        Interfaz.AplicarTema(AppBandeja.TemaEsClaro(ui.Tema));
        BackColor = Interfaz.Claro ? Color.FromArgb(243, 243, 246) : Color.FromArgb(28, 28, 30);
        if (IsHandleCreated) BarraTitulo();
        Invalidate();
    }

    void BarraTitulo()
    {
        try { int si = Interfaz.Claro ? 0 : 1; if (DwmSetWindowAttribute(Handle, 20, ref si, 4) != 0) DwmSetWindowAttribute(Handle, 19, ref si, 4); } catch { }
    }

    void CambioDeWindows(object s, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (ui.Tema == 0 && !IsDisposed) { try { BeginInvoke((Action)AplicarTema); } catch { } }
    }

    protected override void OnFormClosed(FormClosedEventArgs e) { Microsoft.Win32.SystemEvents.UserPreferenceChanged -= CambioDeWindows; DetenerPrueba(); animador.Stop(); animador.Dispose(); base.OnFormClosed(e); }

    public void PonerDatos(List<Dispositivo> lista)
    {
        ui.Datos = lista;
        RevisarAnimacion();
        AjustarAlto();
        Invalidate();
    }

    void AjustarAlto()
    {
        // La ventana crece si hay muchos dispositivos, así entra todo sin barra de desplazamiento
        // Minimizada, Windows informa un tamaño de 0: no tocarla (si no, al restaurarla aparece corrida)
        if (WindowState == FormWindowState.Minimized || !Visible) return;
        float e = Escala;
        int alto = Math.Max(470, ui.AltoNecesario());
        int max = (int)(Screen.FromControl(this).WorkingArea.Height * 0.9 / e);
        alto = Math.Min(alto, max);
        var nuevo = new Size((int)(820 * e), (int)(alto * e));
        if (ClientSize.Height < nuevo.Height) { ClientSize = nuevo; Centrar(); }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        // Si algo falla al dibujar, se anota y se muestra un aviso en vez de la cruz roja de Windows
        try { Dibujar(e); }
        catch (Exception ex)
        {
            Registro.Error("Dibujar " + ui.Categoria, ex);
            try
            {
                e.Graphics.ResetTransform();
                e.Graphics.Clear(Interfaz.Claro ? Color.FromArgb(243, 243, 246) : Color.FromArgb(28, 28, 30));
                if (fuenteError == null) fuenteError = new Font("Segoe UI", 16 * Escala, FontStyle.Bold, GraphicsUnit.Pixel);
                TextRenderer.DrawText(e.Graphics, "Hubo un problema al mostrar esta pantalla.\nVolviendo a Todos los dispositivos...", fuenteError,
                    ClientRectangle, Interfaz.Claro ? Color.Black : Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
            }
            catch { }
            if (ui.Categoria != Cat.Todos) { ui.Categoria = Cat.Todos; BeginInvoke((Action)Invalidate); }
        }
    }

    void Dibujar(PaintEventArgs e)
    {
        float s = Escala;
        e.Graphics.ScaleTransform(s, s);
        var m = PointToClient(Cursor.Position);
        ui.Mouse = new Point((int)(m.X / s), (int)(m.Y / s));
        ui.Pintar(e.Graphics, (int)(ClientSize.Width / s), (int)(ClientSize.Height / s));
        if (ui.Categoria != Cat.Config) ui.CajaBusqueda = Rectangle.Empty;
        if (ui.Categoria == Cat.Config || (buscador != null && buscador.Visible)) BeginInvoke((Action)UbicarBuscador);
        // Quitar el resaltado de la opción buscada después de 3 segundos
        if (ui.Resaltar != null && DateTime.Now < ui.ResaltarHasta && !resaltadoPendiente)
        {
            resaltadoPendiente = true;
            var t = new System.Windows.Forms.Timer { Interval = 3100 };
            t.Tick += (s2, e2) => { t.Stop(); t.Dispose(); resaltadoPendiente = false; Invalidate(); };
            t.Start();
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        float s = Escala;
        var p = new Point((int)(e.X / s), (int)(e.Y / s));
        bool sobre = ui.Zonas.Exists(z => z.Key.Contains(p));
        Cursor = sobre ? Cursors.Hand : Cursors.Default;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); Invalidate(); }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (editor != null && editor.Visible) CerrarEditor(true);
        if (e.Button != MouseButtons.Left) return;
        float s = Escala;
        var p = new Point((int)(e.X / s), (int)(e.Y / s));
        foreach (var z in ui.Zonas.ToArray())
            if (z.Key.Contains(p)) { if (z.Value != null) z.Value(); break; }
    }
}
// ---- Aviso flotante: un cartel propio que queda encima de cualquier juego o programa ----
class AvisoFlotante : Form
{
    static AvisoFlotante actual;

    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool UpdateLayeredWindow(IntPtr h, IntPtr hdcDst, ref Point pDst, ref Size size, IntPtr hdcSrc, ref Point pSrc, int key, ref BLEND blend, int flags);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr o);

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct BLEND { public byte Op, Flags, Alpha, Format; }

    static readonly IntPtr ENCIMA_DE_TODO = new IntPtr(-1);
    const uint SWP_NOSIZE = 1, SWP_NOMOVE = 2, SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40;

    readonly Bitmap imagen;
    readonly System.Windows.Forms.Timer reloj = new System.Windows.Forms.Timer { Interval = 30 };
    int ms;
    const int Entrada = 220, Duracion = 7000, Salida = 450;

    public static void Mostrar(string titulo, string detalle, int tipo)
    {
        if (actual != null && !actual.IsDisposed) actual.Close();
        SonidoAviso.Sonar(AppBandeja.LeerInt("SonidoAviso", 0));
        actual = new AvisoFlotante(titulo, detalle, tipo);
        actual.Arrancar();
    }

    AvisoFlotante(string titulo, string detalle, int tipo)
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        float esc;
        using (var g = CreateGraphics()) esc = g.DpiX / 96f;
        imagen = Dibujar(titulo, detalle, tipo, esc);
        Size = imagen.Size;
        reloj.Tick += (s, e) => Paso();
    }

    protected override bool ShowWithoutActivation { get { return true; } } // no te saca del juego
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // capa transparente + no roba el foco + no aparece en Alt+Tab + los clics pasan de largo
            cp.ExStyle |= 0x80000 | 0x8000000 | 0x80 | 0x20 | 0x8;
            return cp;
        }
    }

    void Arrancar()
    {
        // Pantalla donde está el juego/programa que estás usando
        var pantalla = Screen.FromHandle(GetForegroundWindow());
        var b = pantalla.Bounds;
        int margen = (int)(24 * (imagen.Width / 360f));
        Location = new Point(b.Right - imagen.Width - margen, b.Top + margen);
        if (!IsHandleCreated) CreateHandle();
        Pintar(0);
        SetWindowPos(Handle, ENCIMA_DE_TODO, Left, Top, Width, Height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        reloj.Start();
    }

    void Paso()
    {
        ms += reloj.Interval;
        int alfa;
        if (ms < Entrada) alfa = 255 * ms / Entrada;
        else if (ms < Entrada + Duracion) alfa = 255;
        else if (ms < Entrada + Duracion + Salida) alfa = 255 - 255 * (ms - Entrada - Duracion) / Salida;
        else { reloj.Stop(); Close(); return; }
        Pintar((byte)Math.Max(0, Math.Min(255, alfa)));
        // Reafirmar que siga arriba (algunos juegos también se ponen "encima de todo")
        SetWindowPos(Handle, ENCIMA_DE_TODO, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    void Pintar(byte alfa)
    {
        IntPtr pantalla = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(pantalla);
        IntPtr hb = imagen.GetHbitmap(Color.FromArgb(0)), viejo = SelectObject(mem, hb);
        try
        {
            var tam = imagen.Size; var origen = Point.Empty; var pos = Location;
            var bl = new BLEND { Op = 0, Flags = 0, Alpha = alfa, Format = 1 };
            UpdateLayeredWindow(Handle, pantalla, ref pos, ref tam, mem, ref origen, 0, ref bl, 2);
        }
        finally
        {
            SelectObject(mem, viejo); DeleteObject(hb); DeleteDC(mem); ReleaseDC(IntPtr.Zero, pantalla);
        }
    }

    // tipo: 0 batería baja (amarillo), 1 muy baja (rojo), 2 carga completa (verde), 3 carga prolongada (azul)
    public static Bitmap Dibujar(string titulo, string detalle, int tipo, float esc)
    {
        // Si el detalle no entra en una línea, el aviso crece para mostrarlo en dos (nunca se corta)
        int alto = 84;
        using (var tmp = new Bitmap(1, 1)) using (var gm = Graphics.FromImage(tmp))
        using (var fdm = new Font("Segoe UI", 13.5f, FontStyle.Regular, GraphicsUnit.Pixel))
            if (gm.MeasureString(detalle ?? "", fdm).Width > 262) alto = 102;
        int W = (int)(360 * esc), H = (int)(alto * esc);
        var bmp = new Bitmap(W, H, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.ScaleTransform(esc, esc);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);
            using (var p = Dibujo.Redondeado(new RectangleF(0.5f, 0.5f, 359, alto - 1), 12))
            {
                using (var b = new LinearGradientBrush(new RectangleF(0, -1, 360, alto + 2), Color.FromArgb(250, 22, 34, 68), Color.FromArgb(250, 12, 19, 42), LinearGradientMode.Vertical)) g.FillPath(b, p);
                using (var pen = new Pen(Color.FromArgb(60, 86, 150), 1f)) g.DrawPath(pen, p);
            }
            // Ícono: pila con poca carga
            Color acento = tipo == 1 ? Color.FromArgb(232, 64, 64) : tipo == 2 ? Color.FromArgb(46, 160, 80) : tipo == 3 ? Color.FromArgb(50, 120, 230) : Color.FromArgb(240, 170, 0);
            float dy = (alto - 84) / 2f;   // el ícono queda centrado aunque el aviso crezca
            using (var p = Dibujo.Redondeado(new RectangleF(16, 18 + dy, 48, 48), 10)) using (var b = new SolidBrush(acento)) g.FillPath(b, p);
            using (var pen = new Pen(Color.White, 2.2f))
            {
                g.DrawRectangle(pen, 26, 34 + dy, 24, 16);
            }
            using (var b = new SolidBrush(Color.White))
            {
                g.FillRectangle(b, 51.5f, 38.5f + dy, 3, 7);
                g.FillRectangle(b, 29, 37 + dy, tipo >= 2 ? 19 : 6, 10); // nivel de la pila
            }
            // Textos
            using (var ft = new Font("Segoe UI", 16, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var fd = new Font("Segoe UI", 13.5f, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var bt = new SolidBrush(Color.FromArgb(245, 245, 247)))
            using (var bd = new SolidBrush(Color.FromArgb(160, 175, 210)))
            using (var sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                g.DrawString(titulo, ft, bt, new RectangleF(80, 20, 264, 24), sf);
                if (alto == 84) g.DrawString(detalle, fd, bd, new RectangleF(80, 45, 264, 22), sf);
                else using (var sf2 = new StringFormat { Trimming = StringTrimming.EllipsisWord })
                    g.DrawString(detalle, fd, bd, new RectangleF(80, 45, 266, 40), sf2);
            }
        }
        return bmp;
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        reloj.Stop(); reloj.Dispose(); imagen.Dispose();
        if (actual == this) actual = null;
        base.OnFormClosed(e);
    }
}
// ---- Buscar y conectar dispositivos Bluetooth desde el programa ----
class Encontrado
{
    public string Nombre;
    public int Categoria;
    public int Estado;          // 0 listo, 1 conectando, 2 conectado, 3 error
    public string Detalle;
    public Emparejar.INFO Info;
}

static class Emparejar
{
    [StructLayout(LayoutKind.Sequential)]
    public struct HORA { public ushort a, b, c, d, e, f, g, h; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct INFO
    {
        public uint dwSize;
        public ulong Direccion;
        public uint Clase;
        public int Conectado, Recordado, Autenticado;
        public HORA Visto, Usado;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string Nombre;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BUSQUEDA
    {
        public uint dwSize;
        public int Autenticados, Recordados, Desconocidos, Conectados, Escanear;
        public byte Tiempo;
        public IntPtr Radio;
    }

    [DllImport("bthprops.cpl", SetLastError = true)] static extern IntPtr BluetoothFindFirstDevice(ref BUSQUEDA p, ref INFO i);
    [DllImport("bthprops.cpl", SetLastError = true)] static extern bool BluetoothFindNextDevice(IntPtr h, ref INFO i);
    [DllImport("bthprops.cpl")] static extern bool BluetoothFindDeviceClose(IntPtr h);
    [DllImport("bthprops.cpl")] static extern uint BluetoothAuthenticateDeviceEx(IntPtr ventana, IntPtr radio, ref INFO i, IntPtr oob, int req);
    [DllImport("bthprops.cpl")] static extern uint BluetoothSetServiceState(IntPtr radio, ref INFO i, ref Guid servicio, uint flags);

    public static bool SinBluetooth;

    // Busca durante ~10 segundos aparatos en modo de emparejamiento
    public static List<Encontrado> Buscar()
    {
        var lista = new List<Encontrado>();
        SinBluetooth = false;
        var p = new BUSQUEDA
        {
            dwSize = (uint)Marshal.SizeOf(typeof(BUSQUEDA)),
            Autenticados = 0, Recordados = 0, Desconocidos = 1, Conectados = 0, Escanear = 1,
            Tiempo = 8
        };
        var i = new INFO { dwSize = (uint)Marshal.SizeOf(typeof(INFO)) };
        IntPtr h = BluetoothFindFirstDevice(ref p, ref i);
        if (h == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            if (err != 259 /* sin resultados */) SinBluetooth = true;
            return lista;
        }
        try
        {
            do
            {
                if (i.Autenticado == 0)
                {
                    string n = string.IsNullOrEmpty(i.Nombre) ? "Dispositivo sin nombre" : i.Nombre;
                    lista.Add(new Encontrado { Nombre = n, Categoria = Bluetooth.Categoria(n, (int)i.Clase), Info = i, Detalle = "Listo para conectar" });
                }
                i = new INFO { dwSize = (uint)Marshal.SizeOf(typeof(INFO)) };
            } while (BluetoothFindNextDevice(h, ref i));
        }
        finally { BluetoothFindDeviceClose(h); }
        return lista;
    }

    static readonly Guid HID = new Guid("00001124-0000-1000-8000-00805F9B34FB");
    static readonly Guid[] AUDIO =
    {
        new Guid("0000110B-0000-1000-8000-00805F9B34FB"), // música
        new Guid("0000110E-0000-1000-8000-00805F9B34FB"), // controles de reproducción
        new Guid("0000111E-0000-1000-8000-00805F9B34FB"), // micrófono (manos libres)
        new Guid("00001108-0000-1000-8000-00805F9B34FB")
    };

    // Devuelve true si quedó conectado
    public static bool Conectar(Encontrado e, IntPtr ventana)
    {
        var info = e.Info;
        uint r = BluetoothAuthenticateDeviceEx(ventana, IntPtr.Zero, ref info, IntPtr.Zero, 0);
        if (r != 0) return false;
        try
        {
            if (e.Categoria == Cat.Auriculares)
                foreach (var g in AUDIO) { var gg = g; BluetoothSetServiceState(IntPtr.Zero, ref info, ref gg, 1); }
            else { var gg = HID; BluetoothSetServiceState(IntPtr.Zero, ref info, ref gg, 1); }
        }
        catch { }
        return true;
    }

    public static void AbrirBluetoothDeWindows()
    {
        try { System.Diagnostics.Process.Start("ms-settings:bluetooth"); }
        catch { try { System.Diagnostics.Process.Start("control.exe", "bthprops.cpl"); } catch { } }
    }
}
// ---- Imagen del control: la foto del usuario (dualsense.png al lado del programa) o un dibujo propio ----
static class ImagenControl
{
    static Image cache;
    static bool buscada;
    public static bool EsFoto;

    public static Image Obtener()
    {
        if (buscada) return cache;
        buscada = true;
        try
        {
            string ruta = Path.Combine(Juegos.CarpetaIconos, "dualsense.png");
            if (!File.Exists(ruta)) ruta = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "dualsense.png");
            if (File.Exists(ruta))
                using (var ms = new MemoryStream(File.ReadAllBytes(ruta))) // se copia para no bloquear el archivo
                using (var img = Image.FromStream(ms)) { cache = new Bitmap(img); EsFoto = true; return cache; }
        }
        catch { }
        cache = Dibujar(128);
        return cache;
    }

    // Control de juego dibujado a mano (original, sin logos)
    public static Bitmap Dibujar(int tam)
    {
        var bmp = new Bitmap(tam, tam);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            float k = tam / 128f;
            g.ScaleTransform(k, k);
            var cuerpo = new[]
            {
                new PointF(30, 38), new PointF(48, 33), new PointF(64, 34), new PointF(80, 33), new PointF(98, 38),
                new PointF(110, 47), new PointF(119, 70), new PointF(118, 92), new PointF(106, 99), new PointF(95, 89),
                new PointF(84, 78), new PointF(64, 76), new PointF(44, 78), new PointF(33, 89), new PointF(22, 99),
                new PointF(10, 92), new PointF(9, 70), new PointF(18, 47)
            };
            using (var p = new GraphicsPath())
            {
                p.AddClosedCurve(cuerpo, 0.45f);
                // sombra
                using (var m = new Matrix()) { var s = (GraphicsPath)p.Clone(); m.Translate(0, 3); s.Transform(m); using (var b = new SolidBrush(Color.FromArgb(90, 0, 0, 0))) g.FillPath(b, s); s.Dispose(); }
                using (var lg = new LinearGradientBrush(new RectangleF(0, 30, 128, 72), Color.FromArgb(250, 251, 253), Color.FromArgb(206, 210, 220), 90f))
                    g.FillPath(lg, p);
                using (var pen = new Pen(Color.FromArgb(160, 166, 178), 1.2f)) g.DrawPath(pen, p);
            }
            // centro oscuro
            using (var p = Dibujo.Redondeado(new RectangleF(40, 50, 48, 24), 9)) using (var b = new SolidBrush(Color.FromArgb(38, 40, 47))) g.FillPath(b, p);
            // panel táctil
            using (var p = Dibujo.Redondeado(new RectangleF(45, 34, 38, 21), 5))
            {
                using (var b = new SolidBrush(Color.FromArgb(232, 234, 240))) g.FillPath(b, p);
                using (var pen = new Pen(Color.FromArgb(170, 176, 188), 1f)) g.DrawPath(pen, p);
            }
            // luces azules
            using (var pen = new Pen(Color.FromArgb(80, 150, 255), 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                g.DrawLine(pen, 42.5f, 38, 42.5f, 53);
                g.DrawLine(pen, 85.5f, 38, 85.5f, 53);
            }
            Color oscuro = Color.FromArgb(62, 66, 76);
            // cruceta
            using (var b = new SolidBrush(oscuro))
            {
                using (var p = Dibujo.Redondeado(new RectangleF(21, 53, 18, 6.5f), 2)) g.FillPath(b, p);
                using (var p = Dibujo.Redondeado(new RectangleF(26.75f, 47.25f, 6.5f, 18), 2)) g.FillPath(b, p);
                // botones de acción
                foreach (var o in new[] { new PointF(0, -7.5f), new PointF(7.5f, 0), new PointF(0, 7.5f), new PointF(-7.5f, 0) })
                    g.FillEllipse(b, 99 + o.X - 3.6f, 56 + o.Y - 3.6f, 7.2f, 7.2f);
                g.FillEllipse(b, 61.5f, 64, 5, 5);
            }
            // palancas
            foreach (var c in new[] { new PointF(51, 71), new PointF(77, 71) })
            {
                using (var b = new SolidBrush(Color.FromArgb(24, 25, 30))) g.FillEllipse(b, c.X - 8, c.Y - 8, 16, 16);
                using (var b = new SolidBrush(Color.FromArgb(70, 74, 84))) g.FillEllipse(b, c.X - 5, c.Y - 5, 10, 10);
            }
        }
        return bmp;
    }
}
// ---- Tipo de puerto USB donde está enchufado el control (2.0 o 3.0) ----
static class PuertoUSB
{
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Locate_DevNodeW(out int inst, string id, int flags);
    [DllImport("cfgmgr32.dll")] static extern int CM_Get_Parent(out int padre, int inst, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_IDW(int inst, StringBuilder sb, int len, int flags);
    [DllImport("cfgmgr32.dll")] static extern int CM_Get_DevNode_PropertyW(int inst, ref DEVPROPKEY k, out uint tipo, byte[] buf, ref int size, int flags);

    [StructLayout(LayoutKind.Sequential)]
    struct DEVPROPKEY { public Guid fmtid; public uint pid; }
    [StructLayout(LayoutKind.Sequential)]
    struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid Clase; public int Flags; public IntPtr Reservado; }
    [StructLayout(LayoutKind.Sequential)]
    struct INFO_V2 { public uint Puerto; public uint Largo; public uint Protocolos; public uint Banderas; }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, EntryPoint = "SetupDiGetClassDevsW")]
    static extern IntPtr SetupDiGetClassDevs(ref Guid g, string enumerador, IntPtr w, int flags);
    [DllImport("setupapi.dll")] static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr di, ref Guid g, int idx, ref SP_DEVICE_INTERFACE_DATA d);
    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceInterfaceDetailW")]
    static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SP_DEVICE_INTERFACE_DATA d, IntPtr det, int size, out int req, IntPtr di);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFile(string n, uint acc, uint share, IntPtr sa, uint disp, uint flags, IntPtr t);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle h, uint code, ref INFO_V2 inB, int inLen, ref INFO_V2 outB, int outLen, out int ret, IntPtr ov);

    static readonly Dictionary<string, string> cache = new Dictionary<string, string>();

    // Devuelve "USB 3.0", "USB 2.0" o "Cable USB" si no se pudo averiguar
    public static string Detectar(string rutaHid)
    {
        string r;
        lock (cache) if (cache.TryGetValue(rutaHid, out r)) return r;
        r = "Cable USB";
        try { r = Averiguar(rutaHid) ?? r; } catch { }
        lock (cache) cache[rutaHid] = r;
        return r;
    }

    static string Averiguar(string ruta)
    {
        // \\?\hid#vid_054c&pid_0ce6&mi_03#7&abc&0&0000#{guid}  ->  HID\VID_054C&PID_0CE6&MI_03\7&ABC&0&0000
        string s = ruta;
        if (s.StartsWith(@"\\?\")) s = s.Substring(4);
        int llave = s.LastIndexOf("#{");
        if (llave > 0) s = s.Substring(0, llave);
        string id = s.Replace('#', '\\');
        int inst;
        if (CM_Locate_DevNodeW(out inst, id, 0) != 0) return null;

        // Subir hasta el dispositivo USB del control
        var sb = new StringBuilder(400);
        int usb = 0;
        for (int i = 0; i < 6; i++)
        {
            int padre;
            if (CM_Get_Parent(out padre, inst, 0) != 0) return null;
            inst = padre;
            sb.Length = 0;
            if (CM_Get_Device_IDW(inst, sb, sb.Capacity, 0) != 0) return null;
            string pid = sb.ToString().ToUpperInvariant();
            if (pid.StartsWith(@"USB\VID_054C") && !pid.Contains("&MI_")) { usb = inst; break; }
        }
        if (usb == 0) return null;

        // Número de puerto
        var kDir = new DEVPROPKEY { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 30 };
        var buf = new byte[16]; int tam = buf.Length; uint tipo;
        if (CM_Get_DevNode_PropertyW(usb, ref kDir, out tipo, buf, ref tam, 0) != 0) return null;
        uint puerto = BitConverter.ToUInt32(buf, 0);

        // Concentrador (hub) al que está enchufado
        int hub;
        if (CM_Get_Parent(out hub, usb, 0) != 0) return null;
        sb.Length = 0;
        if (CM_Get_Device_IDW(hub, sb, sb.Capacity, 0) != 0) return null;
        string idHub = sb.ToString();

        var gHub = new Guid("f18a0e88-c30c-11d0-8815-00a0c906bed8");
        IntPtr set = SetupDiGetClassDevs(ref gHub, idHub, IntPtr.Zero, 0x2 | 0x10);
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return null;
        string rutaHub = null;
        try
        {
            var d = new SP_DEVICE_INTERFACE_DATA(); d.cbSize = Marshal.SizeOf(d);
            if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref gHub, 0, ref d)) return null;
            int req;
            SetupDiGetDeviceInterfaceDetail(set, ref d, IntPtr.Zero, 0, out req, IntPtr.Zero);
            IntPtr det = Marshal.AllocHGlobal(req);
            try
            {
                Marshal.WriteInt32(det, IntPtr.Size == 8 ? 8 : 6);
                if (SetupDiGetDeviceInterfaceDetail(set, ref d, det, req, out req, IntPtr.Zero))
                    rutaHub = Marshal.PtrToStringUni(new IntPtr(det.ToInt64() + 4));
            }
            finally { Marshal.FreeHGlobal(det); }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        if (rutaHub == null) return null;

        using (var h = CreateFile(rutaHub, 0x40000000, 0x2, IntPtr.Zero, 3, 0, IntPtr.Zero))
        {
            if (h.IsInvalid) return null;
            var info = new INFO_V2 { Puerto = puerto, Largo = 16, Protocolos = 0x4 };
            int ret;
            if (!DeviceIoControl(h, 0x22045C, ref info, 16, ref info, 16, out ret, IntPtr.Zero)) return null;
            if ((info.Protocolos & 0x4) != 0) return "USB 3.0";
            if ((info.Protocolos & 0x2) != 0) return "USB 2.0";
            if ((info.Protocolos & 0x1) != 0) return "USB 1.1";
        }
        return null;
    }
}

// ---- Escucha a Windows: cada vez que se conecta o desconecta algo, avisa al instante ----
class EscuchaDispositivos : NativeWindow
{
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, uint mod, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);
    public event Action Cambio, Atajo;
    bool atajoActivo;
    public EscuchaDispositivos() { CreateHandle(new CreateParams { Caption = "BateriaDualSense_Escucha" }); }

    // Ctrl + Alt + B
    public bool ActivarAtajo(bool si)
    {
        if (si && !atajoActivo) atajoActivo = RegisterHotKey(Handle, 1, 0x0002 | 0x0001 | 0x4000, 0x42);
        else if (!si && atajoActivo) { UnregisterHotKey(Handle, 1); atajoActivo = false; }
        return atajoActivo;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0219 /* WM_DEVICECHANGE */ && Cambio != null) Cambio();
        if (m.Msg == 0x0312 /* WM_HOTKEY */ && Atajo != null) Atajo();
        base.WndProc(ref m);
    }
}
// ---- Historial de batería y cálculo de cuánto dura ----
class Muestra { public DateTime T; public int P; public int E; } // E: 0 descargando, 1 cargando, 2 lleno, 3 desconectado

static class Historial
{
    static readonly Dictionary<string, List<Muestra>> datos = new Dictionary<string, List<Muestra>>();
    static string Carpeta { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BateriaDualSense"); } }
    static string Archivo(string clave)
    {
        var limpio = new StringBuilder();
        foreach (char ch in clave) if (char.IsLetterOrDigit(ch)) limpio.Append(ch);
        string n = limpio.ToString(); if (n.Length > 40) n = n.Substring(n.Length - 40);
        return Path.Combine(Carpeta, "historial_" + n + ".txt");
    }

    public static void Olvidar() { lock (datos) datos.Clear(); }   // vuelve a leer los archivos (tras restaurar una copia)

    public static List<Muestra> De(string clave)
    {
        lock (datos)
        {
            List<Muestra> l;
            if (datos.TryGetValue(clave, out l)) return l;
            l = new List<Muestra>();
            try
            {
                string a = Archivo(clave);
                if (File.Exists(a))
                {
                    var limite = DateTime.Now.AddDays(-30);
                    foreach (var linea in File.ReadAllLines(a))
                    {
                        var p = linea.Split(';');
                        if (p.Length != 3) continue;
                        long t; int pc, e;
                        if (!long.TryParse(p[0], out t) || !int.TryParse(p[1], out pc) || !int.TryParse(p[2], out e)) continue;
                        var m = new Muestra { T = new DateTime(t), P = pc, E = e };
                        if (m.T >= limite && m.T <= DateTime.Now.AddMinutes(5)) l.Add(m);
                    }
                    // Al abrir el programa: cortar la última sesión donde terminó (no contar el tiempo que estuvo cerrado)
                    if (l.Count > 0 && l[l.Count - 1].E != 3) l.Add(new Muestra { T = l[l.Count - 1].T, P = l[l.Count - 1].P, E = 3 });
                    Reescribir(clave, l); // también borra lo de más de 30 días
                }
            }
            catch { }
            datos[clave] = l;
            return l;
        }
    }

    // Se llama en cada lectura: solo guarda cuando algo cambió (ocupa muy poco)
    public static void Registrar(string clave, int porcentaje, int estado)
    {
        var l = De(clave);
        lock (datos)
        {
            var ult = l.Count > 0 ? l[l.Count - 1] : null;
            if (ult != null && ult.P == porcentaje && ult.E == estado) return;
            if (ult != null && ult.E == 3 && estado == 3) return;
            var m = new Muestra { T = DateTime.Now, P = porcentaje, E = estado };
            l.Add(m);
            try
            {
                Directory.CreateDirectory(Carpeta);
                File.AppendAllText(Archivo(clave), m.T.Ticks + ";" + m.P + ";" + m.E + Environment.NewLine);
            }
            catch { }
        }
    }

    static void Reescribir(string clave, List<Muestra> l)
    {
        try
        {
            Directory.CreateDirectory(Carpeta);
            var sb = new StringBuilder();
            foreach (var m in l) sb.Append(m.T.Ticks).Append(';').Append(m.P).Append(';').Append(m.E).AppendLine();
            File.WriteAllText(Archivo(clave), sb.ToString());
        }
        catch { }
    }

    // ---- Estimaciones ----
    public const double DescargaTipica = 20;  // %/hora (una carga completa ≈ 5 h)
    public const double CargaTipica = 33;     // %/hora (≈ 3 h de 0 a 100)

    // Velocidad media en %/hora. propio = true si sale del uso real de este control
    public static double Velocidad(string clave, bool carga, out bool propio, out int sesiones)
    {
        var l = De(clave);
        double puntos = 0, horas = 0; sesiones = 0;
        lock (datos)
        {
            int i = 0;
            while (i < l.Count)
            {
                if (l[i].E != (carga ? 1 : 0)) { i++; continue; }
                int j = i;
                while (j + 1 < l.Count && l[j + 1].E == l[i].E) j++;
                var ini = l[i];
                var fin = l[j];
                // Si la carga terminó en "lleno", contar hasta ese momento como 100%
                if (carga && j + 1 < l.Count && l[j + 1].E == 2) fin = new Muestra { T = l[j + 1].T, P = 100 };
                double cambio = carga ? fin.P - ini.P : ini.P - fin.P;
                double h = (fin.T - ini.T).TotalHours;
                if (cambio >= 20 && h >= 0.25) { puntos += cambio; horas += h; sesiones++; }
                i = j + 1;
            }
        }
        propio = sesiones > 0 && horas > 0;
        if (!propio) return carga ? CargaTipica : DescargaTipica;
        double v = puntos / horas;
        return Math.Max(3, Math.Min(150, v));
    }

    // Salud: compara cuánto dura una carga ahora con lo que duraba al empezar a medir
    public static int Salud(string clave, out string estado, out string desde)
    {
        bool propio; int ses;
        double v = Velocidad(clave, false, out propio, out ses);
        estado = "Midiendo"; desde = "Hacen falta 2 sesiones de uso";
        if (!propio || ses < 2) return -1;
        double dur = 100 / v;
        string a = Path.Combine(Carpeta, "referencia_" + Path.GetFileNameWithoutExtension(Archivo(clave)).Replace("historial_", "") + ".txt");
        double refHoras; DateTime refFecha;
        try
        {
            var p = File.Exists(a) ? File.ReadAllText(a).Split(';') : null;
            if (p == null || p.Length != 2 || !double.TryParse(p[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out refHoras))
            {
                refHoras = dur; refFecha = DateTime.Now;
                Directory.CreateDirectory(Carpeta);
                File.WriteAllText(a, dur.ToString(System.Globalization.CultureInfo.InvariantCulture) + ";" + refFecha.Ticks);
            }
            else refFecha = new DateTime(long.Parse(p[1]));
        }
        catch { return -1; }
        int salud = (int)Math.Round(Math.Min(100, dur / refHoras * 100));
        estado = salud >= 90 ? "Muy buena" : salud >= 75 ? "Buena" : salud >= 60 ? "Desgastada" : "Muy desgastada";
        desde = "Desde el " + refFecha.ToString("dd/MM/yyyy");
        return salud;
    }

    public static string Duracion(double horas)
    {
        if (horas < 0) horas = 0;
        int min = (int)Math.Round(horas * 60 / 10.0) * 10;
        if (min < 10) return "menos de 10 min";
        if (min < 60) return min + " min";
        int h = min / 60, m = min % 60;
        return m == 0 ? h + " h" : h + " h " + m + " min";
    }

    // Texto corto para la tarjeta: "Quedan ~3 h" / "Completa en ~40 min"
    public static string Restante(string clave, int porcentaje, bool cargando, bool lleno)
    {
        if (lleno) return null;
        bool propio; int s;
        if (cargando)
        {
            double v = Velocidad(clave, true, out propio, out s);
            return "Completa en ~" + Duracion((100 - porcentaje) / v);
        }
        double d = Velocidad(clave, false, out propio, out s);
        return "Quedan ~" + Duracion(porcentaje / d);
    }
}
// ---- Cartel fijo encima del juego (se muestra/oculta con Ctrl+Alt+B) ----
class CartelFijo : Form
{
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool UpdateLayeredWindow(IntPtr h, IntPtr hdcDst, ref Point pDst, ref Size size, IntPtr hdcSrc, ref Point pSrc, int key, ref BLEND blend, int flags);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr o);
    [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BLEND { public byte Op, Flags, Alpha, Format; }

    static readonly IntPtr ENCIMA = new IntPtr(-1);
    readonly System.Windows.Forms.Timer arriba = new System.Windows.Forms.Timer { Interval = 1000 };
    // Animación de los puntos de Rocket League cuando suben o bajan
    readonly System.Windows.Forms.Timer anim = new System.Windows.Forms.Timer { Interval = 30 };
    int ptsPrevio = int.MinValue, animDesde, animHasta; string modoPrevio; DateTime animInicio;
    const double DuracionAnim = 1.8;
    List<Dispositivo> datos = new List<Dispositivo>();
    float esc = 1;

    public CartelFijo()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        using (var g = CreateGraphics()) esc = g.DpiX / 96f;
        // Reafirmar cada segundo que siga encima (algunos juegos se ponen arriba)
        arriba.Tick += (s, e) =>
        {
            if (!IsHandleCreated) return;
            SetWindowPos(Handle, ENCIMA, 0, 0, 0, 0, 0x1 | 0x2 | 0x10);
            try { Pintar(); } catch (Exception ex) { Registro.Error("Cartel fijo", ex); }   // solo redibuja si algo cambió
        };
        anim.Tick += (s, e) => { try { Pintar(); } catch (Exception ex) { anim.Stop(); Widgets.AnimT = -1; Registro.Error("Animación de puntos", ex); } };
    }

    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams
    {
        get { var cp = base.CreateParams; cp.ExStyle |= 0x80000 | 0x8000000 | 0x80 | 0x20 | 0x8; return cp; }
    }

    public void Mostrar(List<Dispositivo> lista)
    {
        datos = lista; firma = "";
        if (!IsHandleCreated) CreateHandle();
        Pintar();
        SetWindowPos(Handle, ENCIMA, Left, Top, Width, Height, 0x10 | 0x40);
        arriba.Start();
    }

    public void Actualizar(List<Dispositivo> lista) { datos = lista; if (IsHandleCreated && arriba.Enabled) Pintar(); }

    string firma = "";

    public void Ocultar() { arriba.Stop(); anim.Stop(); Widgets.AnimT = -1; if (IsHandleCreated) SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, 0x1 | 0x2 | 0x10 | 0x80); }

    public bool Visible2 { get { return arriba.Enabled; } }

    void Pintar()
    {
        var controles = datos.FindAll(d => d.EsDualSense);
        int estilo = Math.Max(0, Math.Min(Widgets.Estilos.Length - 1, AppBandeja.LeerInt("CF_Estilo", 1)));
        var fichas = DatosCartel.Fichas(datos);
        // ¿Cambiaron los puntos de Rocket League? → animación: el número cuenta hasta el nuevo y sube el +/− en color
        var frl = fichas.Find(x => x.Puntos != null);
        if (frl != null)
        {
            int pts = int.Parse(frl.Puntos);
            if (ptsPrevio != int.MinValue && modoPrevio == frl.Etiqueta && pts != ptsPrevio && arriba.Enabled)
            {
                animDesde = ptsPrevio; animHasta = pts;
                Widgets.AnimDelta = pts - animDesde;
                animInicio = DateTime.Now; anim.Start();
            }
            ptsPrevio = pts; modoPrevio = frl.Etiqueta;
            if (anim.Enabled)
            {
                double p = (DateTime.Now - animInicio).TotalSeconds / DuracionAnim;
                if (p >= 1) { anim.Stop(); Widgets.AnimT = -1; }
                else
                {
                    Widgets.AnimT = (float)p;
                    double cuenta = Math.Min(1, p / 0.55); cuenta = 1 - Math.Pow(1 - cuenta, 3);   // cuenta rápido y frena
                    frl.Puntos = ((int)Math.Round(animDesde + (animHasta - animDesde) * cuenta)).ToString();
                }
            }
        }
        else { anim.Stop(); Widgets.AnimT = -1; }
        var extras = new List<KeyValuePair<string, string>>();
        foreach (var x in fichas) extras.Add(new KeyValuePair<string, string>(x.Etiqueta, x.Valor + (string.IsNullOrEmpty(x.Sub) ? "" : (x.ColorSub != 0 ? "  " : " · ") + x.Sub)
            + (x.Puntos != null ? " · " + x.Puntos + (x.Cambio != 0 ? " (" + Widgets.TextoCambio(x.Cambio) + ")" : "") : "")));
        // Rocket League: lo que falta va en una fila aparte para que no se corte
        for (int i = fichas.Count - 1; i >= 0; i--)
            if (fichas[i].Puntos != null && fichas[i].Nota != null) extras.Insert(i + 1, new KeyValuePair<string, string>("Para subir", fichas[i].Nota));
        var sb = new StringBuilder();
        sb.Append(estilo).Append('|');
        foreach (var d in controles) sb.Append(d.Nombre).Append(d.Porcentaje).Append(d.Cargando).Append(d.Lleno).Append(d.Restante).Append('|');
        foreach (var x in extras) sb.Append(x.Key).Append(x.Value).Append('|');
        sb.Append(Screen.FromHandle(GetForegroundWindow()).Bounds).Append(Widgets.AnimT);
        string f = sb.ToString();
        if (f == firma) return;
        firma = f;
        using (var bmp = estilo == 0 ? Dibujar(controles, esc, extras) : Widgets.Dibujar(estilo, controles, fichas, esc))
        {
            var pant = Screen.FromHandle(GetForegroundWindow()).Bounds;
            int m = (int)(16 * esc);
            Location = new Point(pant.Right - bmp.Width - m, pant.Top + m);
            Size = bmp.Size;
            IntPtr sdc = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(sdc);
            IntPtr hb = bmp.GetHbitmap(Color.FromArgb(0)), viejo = SelectObject(mem, hb);
            try
            {
                var tam = bmp.Size; var org = Point.Empty; var pos = Location;
                var bl = new BLEND { Alpha = 255, Format = 1 };
                UpdateLayeredWindow(Handle, sdc, ref pos, ref tam, mem, ref org, 0, ref bl, 2);
            }
            finally { SelectObject(mem, viejo); DeleteObject(hb); DeleteDC(mem); ReleaseDC(IntPtr.Zero, sdc); }
        }
    }

    public static Bitmap Dibujar(List<Dispositivo> controles, float esc) { return Dibujar(controles, esc, new List<KeyValuePair<string, string>>()); }

    const int AltoExtra = 24;
    public static Bitmap Dibujar(List<Dispositivo> controles, float esc, List<KeyValuePair<string, string>> extras)
    {
        int filas = Math.Max(1, controles.Count);
        int altoExtras = extras.Count == 0 ? 0 : 8 + extras.Count * AltoExtra;
        // Ancho según lo más largo (que no se corte ningún texto), entre 230 y 400
        float ancho = 230;
        using (var tmp = new Bitmap(1, 1)) using (var gm = Graphics.FromImage(tmp))
        using (var fl0 = new Font("Segoe UI", 12, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var fv0 = new Font("Segoe UI", 12, FontStyle.Bold, GraphicsUnit.Pixel))
            foreach (var x in extras) ancho = Math.Max(ancho, 14 + gm.MeasureString(x.Key, fl0).Width + 14 + gm.MeasureString(x.Value, fv0).Width + 16);
        int AW = (int)Math.Ceiling(Math.Min(400, ancho));
        int W = (int)(AW * esc), H = (int)((14 + filas * 40 + altoExtras) * esc);
        var bmp = new Bitmap(W, H, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.ScaleTransform(esc, esc);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);
            using (var p = Dibujo.Redondeado(new RectangleF(0.5f, 0.5f, AW - 1, 13 + filas * 40 + altoExtras), 10))
            {
                using (var b = new SolidBrush(Color.FromArgb(225, 22, 22, 26))) g.FillPath(b, p);
                using (var pen = new Pen(Color.FromArgb(90, 255, 255, 255))) g.DrawPath(pen, p);
            }
            using (var fn = new Font("Segoe UI", 13, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var fp = new Font("Segoe UI", 15, FontStyle.Bold, GraphicsUnit.Pixel))
            {
                DibujarExtras(g, extras, 7 + filas * 40, AW);
                if (controles.Count == 0)
                {
                    using (var b = new SolidBrush(Color.FromArgb(200, 200, 206))) g.DrawString("DualSense no conectado", fn, b, 14, 18);
                    return bmp;
                }
                int y = 7;
                foreach (var d in controles)
                {
                    bool baja = !d.Cargando && !d.Lleno && d.Porcentaje < 20;
                    Color col = baja ? Color.FromArgb(240, 82, 82) : (d.Cargando || d.Lleno) ? Color.FromArgb(63, 200, 90) : Color.FromArgb(90, 150, 250);
                    // pila
                    var pila = new RectangleF(14, y + 11, 30, 16);
                    using (var pen = new Pen(Color.FromArgb(230, 230, 235), 2)) g.DrawRectangle(pen, pila.X, pila.Y, pila.Width, pila.Height);
                    using (var b = new SolidBrush(Color.FromArgb(230, 230, 235))) g.FillRectangle(b, pila.Right + 1, pila.Y + 4, 3, 8);
                    using (var b = new SolidBrush(col)) g.FillRectangle(b, pila.X + 3, pila.Y + 3, (pila.Width - 6) * Math.Max(0.08f, d.Porcentaje / 100f), pila.Height - 6);
                    using (var b = new SolidBrush(Color.White)) g.DrawString(d.Nombre, fn, b, 54, y + 10);
                    string t = d.Porcentaje + "%" + (d.Cargando && !d.Lleno ? " ⚡" : "");
                    using (var sf = new StringFormat { Alignment = StringAlignment.Far })
                    using (var b = new SolidBrush(baja ? col : Color.White)) g.DrawString(t, fp, b, new RectangleF(AW - 110, y + 8, 98, 24), sf);
                    y += 40;
                }
            }
        }
        return bmp;
    }

    static void DibujarExtras(Graphics g, List<KeyValuePair<string, string>> extras, int y, int AW)
    {
        if (extras.Count == 0) return;
        int A = AW - 28;   // ancho útil (antes fijo en 202)
        using (var p = new Pen(Color.FromArgb(50, 255, 255, 255))) g.DrawLine(p, 14, y + 2, 14 + A, y + 2);
        y += 8;
        using (var fl = new Font("Segoe UI", 12, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var fv = new Font("Segoe UI", 12, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var gris = new SolidBrush(Color.FromArgb(175, 175, 185)))
        using (var blanco = new SolidBrush(Color.White))
        using (var izq = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
        using (var der = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            foreach (var x in extras)
            {
                float anchoV = g.MeasureString(x.Value, fv).Width;
                g.DrawString(x.Key, fl, gris, new RectangleF(14, y, A - anchoV - 8, AltoExtra), izq);
                int corte = x.Value.IndexOf("  ");
                if (corte > 0 && (x.Value.Contains("▲") || x.Value.Contains("▼")))
                {
                    // Precio en blanco y la variación en verde (sube) o rojo (baja)
                    string precio = x.Value.Substring(0, corte), cambio = x.Value.Substring(corte + 2);
                    bool sube = cambio.Contains("▲");
                    float anchoC = g.MeasureString(cambio, fv).Width;
                    using (var c = new SolidBrush(sube ? Color.FromArgb(63, 200, 90) : Color.FromArgb(240, 82, 82)))
                        g.DrawString(cambio, fv, c, new RectangleF(14, y, A, AltoExtra), der);
                    g.DrawString(precio, fv, blanco, new RectangleF(14, y, A - anchoC - 4, AltoExtra), der);
                }
                else if (Widgets.AnimT >= 0 && x.Key.StartsWith("Rango "))
                {
                    // Rocket League cambiando: la fila en color y el +/− subiendo a la derecha
                    using (var c = new SolidBrush(Widgets.ColorAnim(Color.White))) g.DrawString(x.Value, fv, c, new RectangleF(14, y, A, AltoExtra), der);
                }
                else g.DrawString(x.Value, fv, blanco, new RectangleF(14, y, A, AltoExtra), der);
                y += AltoExtra;
            }
    }

    protected override void OnFormClosed(FormClosedEventArgs e) { arriba.Stop(); arriba.Dispose(); base.OnFormClosed(e); }
}

// ---- Íconos incluidos dentro del programa (dibujos de Font Awesome Free, licencia libre) ----
// Se guardan como contornos y se dibujan como figuras: se ven iguales en cualquier PC, sin instalar fuentes.
static class Iconos
{
    static Dictionary<int, GraphicsPath> figuras;

    static void Cargar()
    {
        figuras = new Dictionary<int, GraphicsPath>();
        try
        {
            using (var s = typeof(Iconos).Assembly.GetManifestResourceStream("iconos.txt"))
            using (var r = new StreamReader(s))
            {
                string linea;
                while ((linea = r.ReadLine()) != null)
                {
                    var p = linea.Split('|');
                    if (p.Length < 3) continue;
                    figuras[Convert.ToInt32(p[0], 16)] = Armar(p[2]);
                }
            }
        }
        catch (Exception ex) { Registro.Error("Íconos", ex); }
    }

    // Convierte el contorno (M, L, Q, C, Z; Y hacia arriba) en una figura
    static GraphicsPath Armar(string datos)
    {
        var gp = new GraphicsPath(FillMode.Winding);
        PointF actual = PointF.Empty;
        foreach (var tok in Regex.Split(datos.Trim(), @"(?=[MLQCZ])"))
        {
            if (tok.Length == 0) continue;
            char op = tok[0];
            var n = tok.Substring(1).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var pts = new List<PointF>();
            for (int i = 0; i + 1 < n.Length; i += 2) pts.Add(new PointF(float.Parse(n[i]), -float.Parse(n[i + 1])));
            switch (op)
            {
                case 'M': gp.StartFigure(); actual = pts[0]; break;
                case 'L': gp.AddLine(actual, pts[0]); actual = pts[0]; break;
                case 'C': gp.AddBezier(actual, pts[0], pts[1], pts[2]); actual = pts[2]; break;
                case 'Q':
                    // Puntos de control seguidos: entre cada par hay un punto implícito sobre la curva
                    for (int i = 0; i < pts.Count - 1; i++)
                    {
                        PointF q = pts[i], fin = i == pts.Count - 2 ? pts[i + 1] : new PointF((pts[i].X + pts[i + 1].X) / 2, (pts[i].Y + pts[i + 1].Y) / 2);
                        var c1 = new PointF(actual.X + 2f / 3 * (q.X - actual.X), actual.Y + 2f / 3 * (q.Y - actual.Y));
                        var c2 = new PointF(fin.X + 2f / 3 * (q.X - fin.X), fin.Y + 2f / 3 * (q.Y - fin.Y));
                        gp.AddBezier(actual, c1, c2, fin); actual = fin;
                    }
                    if (pts.Count == 1) { gp.AddLine(actual, pts[0]); actual = pts[0]; }
                    break;
                case 'Z': gp.CloseFigure(); break;
            }
        }
        return gp;
    }

    // Dibuja el ícono centrado en el rectángulo, con su lado más largo = px
    public static void Dibujar(Graphics g, string ic, float px, Color c, RectangleF r)
    {
        if (figuras == null) Cargar();
        GraphicsPath f;
        if (string.IsNullOrEmpty(ic) || !figuras.TryGetValue(ic[0], out f)) return;
        var b = f.GetBounds();
        if (b.Width <= 0 || b.Height <= 0) return;
        float esc = px / Math.Max(b.Width, b.Height);
        var estado = g.Save();
        g.TranslateTransform(r.X + r.Width / 2, r.Y + r.Height / 2);
        g.ScaleTransform(esc, esc);
        g.TranslateTransform(-(b.X + b.Width / 2), -(b.Y + b.Height / 2));
        using (var br = new SolidBrush(c)) g.FillPath(br, f);
        g.Restore(estado);
    }
}

// ---- Estilos de "mini widgets" para la batería sobre el juego ----
static class Widgets
{
    public static readonly string[] Estilos = { "Lista", "Tarjetas", "Cristal", "Píldoras" };
    public static readonly Color[] Acentos = { Color.FromArgb(90, 150, 250), Color.FromArgb(175, 125, 255), Color.FromArgb(40, 205, 175), Color.FromArgb(255, 160, 60) };
    static readonly Color Verde = Color.FromArgb(63, 200, 90), Rojo = Color.FromArgb(240, 82, 82);

    static Color ColorBateria(Dispositivo d)
    {
        bool baja = !d.Cargando && !d.Lleno && d.Porcentaje < 20;
        return baja ? Rojo : (d.Cargando || d.Lleno) ? Verde : Color.FromArgb(90, 150, 250);
    }
    static string SubBateria(Dispositivo d)
    {
        return d.Lleno ? "Completa" : d.Cargando ? "Cargando" : string.IsNullOrEmpty(d.Restante) ? "En uso" : d.Restante.Replace("Quedan ", "");
    }

    // Texto que se achica solo si no entra
    static void TextoAjustado(Graphics g, string s, float tam, float min, FontStyle estilo, Color c, RectangleF r, StringAlignment al)
    {
        if (string.IsNullOrEmpty(s)) return;
        float t = tam;
        Font f = null;
        try
        {
            while (true)
            {
                if (f != null) f.Dispose();
                f = new Font("Segoe UI", t, estilo, GraphicsUnit.Pixel);
                if (g.MeasureString(s, f).Width <= r.Width + 2 || t <= min) break;
                t -= 1;
            }
            using (var b = new SolidBrush(c))
            using (var sf = new StringFormat { Alignment = al, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(s, f, b, r, sf);
        }
        finally { if (f != null) f.Dispose(); }
    }

    static void Icono(Graphics g, string ic, float px, Color c, RectangleF r) { Iconos.Dibujar(g, ic, px, c, r); }

    // Color de cada barrita según su lugar: rojo (izquierda) → amarillo → verde (derecha)
    public static Color ColorBarrita(int i, int total)
    {
        double t = total <= 1 ? 1 : i / (double)(total - 1);
        int rr, gg;
        if (t < 0.5) { rr = 245; gg = (int)(70 + 140 * (t / 0.5)); } else { rr = (int)(245 - 190 * ((t - 0.5) / 0.5)); gg = 210; }
        return Color.FromArgb(rr, gg, 70);
    }

    public static string TextoCambio(int c) { return c > 0 ? "+" + c : "−" + (-c); }

    // ---- Animación de puntos (la maneja el cartel): AnimT va de 0 a 1, -1 = sin animación ----
    public static float AnimT = -1; public static int AnimDelta;
    public static Color ColorAnim(Color normal)
    {
        if (AnimT < 0) return normal;
        Color c = AnimDelta >= 0 ? Verde : Rojo;
        float k = Math.Max(0f, (AnimT - 0.45f) / 0.55f);   // empieza en color y vuelve a blanco
        return Color.FromArgb((int)(c.R + (normal.R - c.R) * k), (int)(c.G + (normal.G - c.G) * k), (int)(c.B + (normal.B - c.B) * k));
    }
    // El "+8" / "−10" que sale de los puntos y sube desvaneciéndose
    public static void Flotante(Graphics g, float xDer, float yBase, float sube)
    {
        if (AnimT < 0 || AnimDelta == 0) return;
        float e = 1 - (float)Math.Pow(1 - AnimT, 2);
        int a = AnimT < 0.55f ? 255 : (int)(255 * Math.Max(0, 1 - (AnimT - 0.55f) / 0.45f));
        float esc = 0.8f + 0.35f * (float)Math.Sin(Math.Min(1, AnimT / 0.25f) * Math.PI / 2);   // aparece creciendo
        Color c = AnimDelta >= 0 ? Verde : Rojo;
        using (var f = new Font("Segoe UI", 15 * esc, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var sf = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center })
        {
            var r = new RectangleF(xDer - 80, yBase - sube * e - 12, 80, 24);
            using (var sombra = new SolidBrush(Color.FromArgb(a * 2 / 3, 0, 0, 0))) g.DrawString(TextoCambio(AnimDelta), f, sombra, new RectangleF(r.X + 1, r.Y + 1, r.Width, r.Height), sf);
            using (var b = new SolidBrush(Color.FromArgb(a, c))) g.DrawString(TextoCambio(AnimDelta), f, b, r, sf);
        }
    }
    // Brillo detrás de los puntos mientras cambian
    static void Brillo(Graphics g, RectangleF r)
    {
        if (AnimT < 0) return;
        int a = (int)(90 * Math.Max(0, 1 - AnimT));
        if (a <= 0) return;
        Color c = AnimDelta >= 0 ? Verde : Rojo;
        using (var p = new GraphicsPath())
        {
            p.AddEllipse(r);
            using (var b = new PathGradientBrush(p) { CenterColor = Color.FromArgb(a, c), SurroundColors = new[] { Color.FromArgb(0, c) } }) g.FillEllipse(b, r);
        }
    }

    // 10 barritas: se prenden tantas como la batería (de a 10%)
    public static void Barritas(Graphics g, RectangleF r, int porcentaje)
    {
        const int n = 10; float gap = 2, w = (r.Width - gap * (n - 1)) / n;
        int llenas = (int)Math.Round(porcentaje / 10.0);
        for (int i = 0; i < n; i++)
        {
            var rb = new RectangleF(r.X + i * (w + gap), r.Y, w, r.Height);
            using (var p = Dibujo.Redondeado(rb, 1.5f))
            using (var b = new SolidBrush(i < llenas ? ColorBarrita(i, n) : Color.FromArgb(45, 255, 255, 255))) g.FillPath(b, p);
        }
    }

    static void Fondo(Graphics g, RectangleF r, float radio, Color acento, bool cristal)
    {
        using (var p = Dibujo.Redondeado(r, radio))
        {
            if (cristal)
            {
                using (var b = new LinearGradientBrush(r, Color.FromArgb(150, acento), Color.FromArgb(215, 18, 18, 24), LinearGradientMode.Horizontal))
                { var bl = new Blend { Positions = new[] { 0f, .45f, 1f }, Factors = new[] { 0f, .85f, 1f } }; b.Blend = bl; g.FillPath(b, p); }
                using (var pen = new Pen(Color.FromArgb(110, acento), 1.2f)) g.DrawPath(pen, p);
            }
            else
            {
                using (var b = new SolidBrush(Color.FromArgb(228, 22, 22, 28))) g.FillPath(b, p);
                using (var pen = new Pen(Color.FromArgb(55, 255, 255, 255))) g.DrawPath(pen, p);
            }
        }
    }

    static Bitmap Lienzo(int w, int h, float esc, out Graphics g)
    {
        var bmp = new Bitmap(Math.Max(1, (int)(w * esc)), Math.Max(1, (int)(h * esc)), System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        g = Graphics.FromImage(bmp);
        g.ScaleTransform(esc, esc);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.Transparent);
        return bmp;
    }

    public static Bitmap Dibujar(int estilo, List<Dispositivo> controles, List<DatosCartel.Ficha> fichas, float esc)
    {
        if (estilo == 2) return Cristal(controles, fichas, esc);
        if (estilo == 3) return Pildoras(controles, fichas, esc);
        return Tarjetas(controles, fichas, esc);
    }

    // ---- 1) Tarjetas: cuadraditos de a dos, como widgets del celular ----
    static Bitmap Tarjetas(List<Dispositivo> controles, List<DatosCartel.Ficha> fichas, float esc)
    {
        const int W = 240, gap = 6, alto = 76, altoBat = 66;
        int cw = (W - gap) / 2;
        int filas = 0, c2 = 0;
        foreach (var f in fichas)
        {
            if (f.IconoExtra != null || f.Puntos != null) { if (c2 == 1) filas++; filas++; c2 = 0; }
            else if (c2 == 1) { filas++; c2 = 0; } else c2 = 1;
        }
        if (c2 == 1) filas++;
        int nb = Math.Max(1, controles.Count);
        int H = nb * (altoBat + gap) + filas * (alto + gap) - gap + 2;
        Graphics g; var bmp = Lienzo(W + 2, H, esc, out g);
        using (g)
        {
            float y = 1;
            if (controles.Count == 0) { Fondo(g, new RectangleF(1, y, W, altoBat), 14, Color.Gray, false); TextoAjustado(g, "DualSense no conectado", 14, 11, FontStyle.Bold, Color.FromArgb(200, 200, 206), new RectangleF(16, y, W - 30, altoBat), StringAlignment.Near); y += altoBat + gap; }
            foreach (var d in controles)
            {
                var r = new RectangleF(1, y, W, altoBat);
                Color c = ColorBateria(d);
                Fondo(g, r, 14, c, false);
                // Pila grande con su color
                var ri = new RectangleF(r.X + 12, r.Y + 13, 40, 40);
                using (var p = Dibujo.Redondeado(ri, 11)) using (var b = new SolidBrush(Color.FromArgb(50, c))) g.FillPath(b, p);
                Icono(g, d.Cargando && !d.Lleno ? DatosCartel.IcRayo : DatosCartel.IcBateria(d.Porcentaje), d.Cargando && !d.Lleno ? 18 : 24, c, ri);
                TextoAjustado(g, d.Nombre, 13, 10, FontStyle.Bold, Color.White, new RectangleF(r.X + 62, r.Y + 12, 100, 20), StringAlignment.Near);
                TextoAjustado(g, SubBateria(d), 11, 9, FontStyle.Regular, Color.FromArgb(170, 170, 182), new RectangleF(r.X + 62, r.Y + 33, r.Right - 98 - (r.X + 62), 20), StringAlignment.Near);
                TextoAjustado(g, d.Porcentaje + "%", 24, 16, FontStyle.Bold, Color.White, new RectangleF(r.Right - 80, r.Y + 8, 68, 34), StringAlignment.Far);
                Barritas(g, new RectangleF(r.Right - 92, r.Y + 44, 80, 9), d.Porcentaje);
                y += altoBat + gap;
            }
            int col = 0;
            for (int i = 0; i < fichas.Count; i++)
            {
                var f = fichas[i];
                if (f.IconoExtra != null)
                {
                    // Hora + clima: tarjeta ancha, hora a la izquierda y clima a la derecha
                    if (col == 1) { y += alto + gap; col = 0; }
                    var rw = new RectangleF(1, y, W, alto);
                    Color az = Acentos[0];
                    Fondo(g, rw, 14, az, false);
                    var ri2 = new RectangleF(rw.X + 10, rw.Y + 10, 26, 26);
                    using (var p = Dibujo.Redondeado(ri2, 8)) using (var b = new SolidBrush(Color.FromArgb(55, az))) g.FillPath(b, p);
                    Icono(g, f.Icono, 12, az, ri2);
                    TextoAjustado(g, "Hora", 11, 9, FontStyle.Regular, Color.FromArgb(170, 170, 182), new RectangleF(rw.X + 42, rw.Y + 13, 80, 20), StringAlignment.Near);
                    TextoAjustado(g, f.Valor, 26, 16, FontStyle.Bold, Color.White, new RectangleF(rw.X + 10, rw.Y + 36, 110, 34), StringAlignment.Near);
                    Color ac = Acentos[2];
                    var rc = new RectangleF(rw.Right - 120, rw.Y + 14, 34, 34);
                    using (var b = new SolidBrush(Color.FromArgb(50, ac))) g.FillEllipse(b, rc);
                    Icono(g, f.IconoExtra, 18, Color.FromArgb(255, 200, 60), rc);
                    TextoAjustado(g, f.ValorExtra ?? "...", 22, 14, FontStyle.Bold, Color.White, new RectangleF(rw.Right - 82, rw.Y + 12, 70, 34), StringAlignment.Far);
                    string cielo = f.Sub != null && f.Sub.Contains(" · ") ? f.Sub.Substring(f.Sub.IndexOf(" · ") + 3) : f.Sub;   // sin repetir la temperatura
                    TextoAjustado(g, cielo, 11, 8, FontStyle.Regular, Color.FromArgb(170, 170, 182), new RectangleF(rw.Right - 160, rw.Y + 50, 148, 16), StringAlignment.Far);
                    y += alto + gap;
                    continue;
                }
                if (f.Puntos != null)
                {
                    // Rocket League con puntos: tarjeta ancha con rango, puntos y cuánto falta
                    if (col == 1) { y += alto + gap; col = 0; }
                    var rw = new RectangleF(1, y, W, alto);
                    Color ar = f.ColorIcono.IsEmpty ? Acentos[1] : f.ColorIcono;
                    Fondo(g, rw, 14, ar, false);
                    var ri2 = new RectangleF(rw.X + 10, rw.Y + 10, 26, 26);
                    using (var p = Dibujo.Redondeado(ri2, 8)) using (var b = new SolidBrush(Color.FromArgb(55, ar))) g.FillPath(b, p);
                    Icono(g, f.Icono, 12, ar, ri2);
                    TextoAjustado(g, f.Etiqueta, 11, 9, FontStyle.Regular, Color.FromArgb(170, 170, 182), new RectangleF(rw.X + 42, rw.Y + 13, 110, 20), StringAlignment.Near);
                    if (f.Cambio != 0 && AnimT < 0) TextoAjustado(g, TextoCambio(f.Cambio), 12, 9, FontStyle.Bold, f.Cambio > 0 ? Verde : Rojo, new RectangleF(rw.Right - 70, rw.Y + 12, 58, 18), StringAlignment.Far);
                    TextoAjustado(g, f.Valor + (f.Sub != null ? " · " + f.Sub : ""), 16, 10, FontStyle.Bold, Color.White, new RectangleF(rw.X + 10, rw.Y + 35, 150, 24), StringAlignment.Near);
                    Brillo(g, new RectangleF(rw.Right - 92, rw.Y + 20, 90, 46));
                    TextoAjustado(g, f.Puntos, 22, 14, FontStyle.Bold, ColorAnim(Color.White), new RectangleF(rw.Right - 80, rw.Y + 28, 68, 30), StringAlignment.Far);
                    Flotante(g, rw.Right - 12, rw.Y + 30, 18);
                    if (f.Avance >= 0)
                    {
                        var rb = new RectangleF(rw.X + 10, rw.Y + 62, 96, 5);
                        using (var p = Dibujo.Redondeado(rb, 2.5f)) using (var b = new SolidBrush(Color.FromArgb(45, 255, 255, 255))) g.FillPath(b, p);
                        var rl = new RectangleF(rb.X, rb.Y, Math.Max(5, rb.Width * f.Avance), rb.Height);
                        using (var p = Dibujo.Redondeado(rl, 2.5f)) using (var b = new SolidBrush(ar)) g.FillPath(b, p);
                        TextoAjustado(g, f.Nota, 10, 8, FontStyle.Regular, Color.FromArgb(170, 170, 182), new RectangleF(rw.X + 112, rw.Y + 57, W - 124, 16), StringAlignment.Far);
                    }
                    y += alto + gap;
                    continue;
                }
                bool sola = (i == fichas.Count - 1 && col == 0);
                float x = 1 + col * (cw + gap);
                var r = new RectangleF(x, y, sola ? W : cw, alto);
                Color a = f.ColorIcono.IsEmpty ? Acentos[f.Grupo] : f.ColorIcono;
                Fondo(g, r, 14, a, false);
                var ri = new RectangleF(r.X + 10, r.Y + 10, 26, 26);
                using (var p = Dibujo.Redondeado(ri, 8)) using (var b = new SolidBrush(Color.FromArgb(55, a))) g.FillPath(b, p);
                Icono(g, f.Icono, 12, a, ri);
                TextoAjustado(g, f.Etiqueta, 11, 9, FontStyle.Regular, Color.FromArgb(170, 170, 182), new RectangleF(r.X + 42, r.Y + 13, r.Width - 50, 20), StringAlignment.Near);
                bool conSub = !string.IsNullOrEmpty(f.Sub);
                TextoAjustado(g, f.Valor, 18, 11, FontStyle.Bold, Color.White, new RectangleF(r.X + 10, r.Y + 38, r.Width - 20 - (conSub && sola ? 90 : 0), 24), StringAlignment.Near);
                if (conSub)
                {
                    Color cs = f.ColorSub == 1 ? Verde : f.ColorSub == 2 ? Rojo : Color.FromArgb(150, 150, 162);
                    if (sola) TextoAjustado(g, f.Sub, 12, 9, FontStyle.Bold, cs, new RectangleF(r.Right - 100, r.Y + 38, 90, 24), StringAlignment.Far);
                    else TextoAjustado(g, f.Sub, 10, 8, f.ColorSub != 0 ? FontStyle.Bold : FontStyle.Regular, cs, new RectangleF(r.X + 10, r.Y + 59, r.Width - 20, 14), StringAlignment.Near);
                }
                if (col == 1 || sola) { y += alto + gap; col = 0; } else col = 1;
            }
        }
        return bmp;
    }

    // ---- 2) Cristal: filas anchas con un brillo del color de cada tipo ----
    static Bitmap Cristal(List<Dispositivo> controles, List<DatosCartel.Ficha> fichas, float esc)
    {
        const int W = 240, gap = 5, alto = 46, altoBat = 58;
        int nb = Math.Max(1, controles.Count);
        int H = nb * (altoBat + gap) + fichas.Count * (alto + gap) - gap + 2;
        Graphics g; var bmp = Lienzo(W + 2, H, esc, out g);
        using (g)
        {
            float y = 1;
            if (controles.Count == 0) { Fondo(g, new RectangleF(1, y, W, altoBat), 23, Color.Gray, true); TextoAjustado(g, "DualSense no conectado", 14, 11, FontStyle.Bold, Color.White, new RectangleF(20, y, W - 30, altoBat), StringAlignment.Near); y += altoBat + gap; }
            foreach (var d in controles)
            {
                var r = new RectangleF(1, y, W, altoBat);
                Color c = ColorBateria(d);
                Fondo(g, r, altoBat / 2f, c, true);
                var ri = new RectangleF(r.X + 9, r.Y + 9, 40, 40);
                using (var b = new SolidBrush(Color.FromArgb(235, 20, 20, 26))) g.FillEllipse(b, ri);
                using (var pen = new Pen(c, 2)) g.DrawEllipse(pen, ri);
                Icono(g, d.Cargando && !d.Lleno ? DatosCartel.IcRayo : DatosCartel.IcBateria(d.Porcentaje), d.Cargando && !d.Lleno ? 16 : 22, c, ri);
                TextoAjustado(g, d.Nombre, 13, 10, FontStyle.Bold, Color.White, new RectangleF(r.X + 58, r.Y + 9, 100, 20), StringAlignment.Near);
                TextoAjustado(g, SubBateria(d), 11, 9, FontStyle.Regular, Color.FromArgb(200, 200, 210), new RectangleF(r.X + 58, r.Y + 29, r.Right - 92 - (r.X + 58), 20), StringAlignment.Near);
                TextoAjustado(g, d.Porcentaje + "%", 22, 15, FontStyle.Bold, Color.White, new RectangleF(r.Right - 82, r.Y + 4, 66, 30), StringAlignment.Far);
                Barritas(g, new RectangleF(r.Right - 86, r.Y + 36, 70, 7), d.Porcentaje);
                y += altoBat + gap;
            }
            foreach (var f in fichas)
            {
                var r = new RectangleF(1, y, W, alto);
                Color a = f.ColorIcono.IsEmpty ? Acentos[f.Grupo] : f.ColorIcono;
                Fondo(g, r, alto / 2f, a, true);
                var ri = new RectangleF(r.X + 7, r.Y + 7, 32, 32);
                using (var b = new SolidBrush(Color.FromArgb(235, 20, 20, 26))) g.FillEllipse(b, ri);
                Icono(g, f.Icono, 13, a, ri);
                if (f.Puntos != null)
                {
                    TextoAjustado(g, f.Valor, 12, 9, FontStyle.Bold, Color.White, new RectangleF(r.X + 47, r.Y + 6, 96, 18), StringAlignment.Near);
                    TextoAjustado(g, f.Etiqueta + (f.Sub != null ? " · " + f.Sub : ""), 10, 8, FontStyle.Regular, Color.FromArgb(200, 200, 212), new RectangleF(r.X + 47, r.Y + 24, 96, 16), StringAlignment.Near);
                    Brillo(g, new RectangleF(W - 110, r.Y - 4, 96, 34));
                    TextoAjustado(g, f.Puntos, 15, 10, FontStyle.Bold, ColorAnim(Color.White), new RectangleF(r.X + 140, r.Y + 5, W - 140 - 16 - (f.Cambio != 0 ? 34 : 0), 20), StringAlignment.Far);
                    if (f.Cambio != 0 && AnimT < 0) TextoAjustado(g, TextoCambio(f.Cambio), 11, 8, FontStyle.Bold, f.Cambio > 0 ? Verde : Rojo, new RectangleF(W - 16 - 32, r.Y + 7, 32, 18), StringAlignment.Far);
                    Flotante(g, W - 14, r.Y + 16, 10);
                    string nc = f.Nota ?? ""; int ip = nc.IndexOf(" para "); if (ip < 0) ip = nc.IndexOf(" a "); if (nc.StartsWith("a punto")) ip = nc.LastIndexOf(" a ");
                    if (ip > 0) nc = nc.Substring(0, ip);   // corto: "faltan ~4" / "a punto de subir"
                    TextoAjustado(g, nc, 10, 7, FontStyle.Regular, Color.FromArgb(170, 170, 182), new RectangleF(r.X + 140, r.Y + 24, W - 140 - 16, 16), StringAlignment.Far);
                    y += alto + gap;
                    continue;
                }
                TextoAjustado(g, f.Etiqueta, 12, 9, FontStyle.Regular, Color.FromArgb(215, 215, 225), new RectangleF(r.X + 47, r.Y, 96, alto), StringAlignment.Near);
                bool conSub = !string.IsNullOrEmpty(f.Sub);
                if (conSub)
                {
                    Color cs = f.ColorSub == 1 ? Verde : f.ColorSub == 2 ? Rojo : Color.FromArgb(160, 160, 172);
                    TextoAjustado(g, f.Valor, 15, 10, FontStyle.Bold, Color.White, new RectangleF(r.X + 140, r.Y + 5, W - 140 - 16, 20), StringAlignment.Far);
                    TextoAjustado(g, f.Sub, 10, 8, f.ColorSub != 0 ? FontStyle.Bold : FontStyle.Regular, cs, new RectangleF(r.X + 140, r.Y + 24, W - 140 - 16, 16), StringAlignment.Far);
                }
                else TextoAjustado(g, f.Valor, 15, 10, FontStyle.Bold, Color.White, new RectangleF(r.X + 140, r.Y, W - 140 - 16, alto), StringAlignment.Far);
                y += alto + gap;
            }
        }
        return bmp;
    }

    // ---- 3) Píldoras: una barrita horizontal arriba, mínima, para no tapar el juego ----
    static Bitmap Pildoras(List<Dispositivo> controles, List<DatosCartel.Ficha> fichas, float esc)
    {
        const int maxW = 470, alto = 34, gap = 6;
        // Medir cada píldora
        var piezas = new List<Tuple<string, Color, string, string, Color>>();   // ícono, color, valor, sub, color sub
        foreach (var d in controles) piezas.Add(Tuple.Create(d.Cargando && !d.Lleno ? DatosCartel.IcRayo : DatosCartel.IcBateria(d.Porcentaje), ColorBateria(d), d.Porcentaje + "%", (string)null, Color.Empty));
        if (controles.Count == 0) piezas.Add(Tuple.Create(DatosCartel.IcBateria(0), Color.Gray, "Sin control", (string)null, Color.Empty));
        foreach (var f in fichas)
        {
            if (f.Puntos != null) { piezas.Add(Tuple.Create(f.Icono, f.ColorIcono.IsEmpty ? Acentos[f.Grupo] : f.ColorIcono, f.Valor + " · " + f.Puntos, f.Cambio != 0 ? TextoCambio(f.Cambio) : null, f.Cambio > 0 ? Verde : Rojo)); continue; }
            piezas.Add(Tuple.Create(f.Icono, f.ColorIcono.IsEmpty ? Acentos[f.Grupo] : f.ColorIcono, f.Valor, f.ColorSub != 0 ? f.Sub : null, f.ColorSub == 1 ? Verde : Rojo));
            if (f.IconoExtra != null) piezas.Add(Tuple.Create(f.IconoExtra, Acentos[2], f.ValorExtra ?? "...", (string)null, Color.Empty));   // el clima al lado de la hora
        }
        var anchos = new List<float>();
        using (var tmp = new Bitmap(1, 1)) using (var gm = Graphics.FromImage(tmp))
        using (var fv = new Font("Segoe UI", 13, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var fs = new Font("Segoe UI", 11, FontStyle.Bold, GraphicsUnit.Pixel))
            foreach (var p in piezas) anchos.Add(36 + gm.MeasureString(p.Item3, fv).Width + (p.Item4 != null ? gm.MeasureString(p.Item4, fs).Width + 4 : 0) + 8);
        // Repartir en filas, alineadas a la derecha (el cartel va arriba a la derecha)
        var filas = new List<List<int>>(); var actual = new List<int>(); float usado = 0;
        for (int i = 0; i < piezas.Count; i++)
        {
            if (actual.Count > 0 && usado + gap + anchos[i] > maxW) { filas.Add(actual); actual = new List<int>(); usado = 0; }
            usado += (actual.Count > 0 ? gap : 0) + anchos[i]; actual.Add(i);
        }
        if (actual.Count > 0) filas.Add(actual);
        float W = 0;
        foreach (var fl in filas) { float w = -gap; foreach (int i in fl) w += anchos[i] + gap; W = Math.Max(W, w); }
        int H = filas.Count * (alto + gap) - gap + 2;
        Graphics g; var bmp = Lienzo((int)W + 3, H, esc, out g);
        using (g)
        using (var fv = new Font("Segoe UI", 13, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var fs = new Font("Segoe UI", 11, FontStyle.Bold, GraphicsUnit.Pixel))
        {
            float y = 1;
            foreach (var fl in filas)
            {
                float w = -gap; foreach (int i in fl) w += anchos[i] + gap;
                float x = 1 + W - w;
                foreach (int i in fl)
                {
                    var p = piezas[i];
                    var r = new RectangleF(x, y, anchos[i], alto);
                    using (var path = Dibujo.Redondeado(r, alto / 2f))
                    {
                        using (var b = new SolidBrush(Color.FromArgb(228, 22, 22, 28))) g.FillPath(b, path);
                        using (var pen = new Pen(Color.FromArgb(120, p.Item2), 1.2f)) g.DrawPath(pen, path);
                    }
                    var ri = new RectangleF(r.X + 5, r.Y + 5, 24, 24);
                    using (var b = new SolidBrush(Color.FromArgb(60, p.Item2))) g.FillEllipse(b, ri);
                    Icono(g, p.Item1, p.Item1 == DatosCartel.IcRayo || p.Item1.Length == 0 || p.Item1[0] < '\uF240' || p.Item1[0] > '\uF244' ? 11 : 15, p.Item2, ri);
                    float tx = r.X + 34;
                    using (var b = new SolidBrush(Color.White)) g.DrawString(p.Item3, fv, b, tx, r.Y + 8);
                    if (p.Item4 != null)
                        using (var b = new SolidBrush(p.Item5)) g.DrawString(p.Item4, fs, b, tx + g.MeasureString(p.Item3, fv).Width + 2, r.Y + 10);
                    x += anchos[i] + gap;
                }
                y += alto + gap;
            }
        }
        return bmp;
    }
}
// ---- Micrófono de la PC: silenciar / activar el micrófono predeterminado ----
static class Microfono
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class Enumerador { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flujo, int estado, out IntPtr lista);
        [PreserveSig] int GetDefaultAudioEndpoint(int flujo, int rol, out IMMDevice disp);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int ctx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr p);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr p);
        [PreserveSig] int GetChannelCount(out uint c);
        [PreserveSig] int SetMasterVolumeLevel(float l, ref Guid g);
        [PreserveSig] int SetMasterVolumeLevelScalar(float l, ref Guid g);
        [PreserveSig] int GetMasterVolumeLevel(out float l);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float l);
        [PreserveSig] int SetChannelVolumeLevel(uint c, float l, ref Guid g);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint c, float l, ref Guid g);
        [PreserveSig] int GetChannelVolumeLevel(uint c, out float l);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint c, out float l);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool m, ref Guid g);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool m);
    }

    static IAudioEndpointVolume Volumen(int rol)
    {
        var en = (IMMDeviceEnumerator)new Enumerador();
        IMMDevice d;
        if (en.GetDefaultAudioEndpoint(1 /* grabación */, rol, out d) != 0 || d == null) return null;
        var iid = typeof(IAudioEndpointVolume).GUID;
        object o;
        if (d.Activate(ref iid, 23, IntPtr.Zero, out o) != 0) return null;
        return o as IAudioEndpointVolume;
    }

    public static bool Silenciado()
    {
        try { var v = Volumen(0); bool m; return v != null && v.GetMute(out m) == 0 && m; } catch { return false; }
    }

    public static bool Alternar()
    {
        bool nuevo = !Silenciado();
        var g = Guid.Empty;
        foreach (int rol in new[] { 0, 2 })   // predeterminado y de comunicaciones (Discord, etc.)
            try { var v = Volumen(rol); if (v != null) v.SetMute(nuevo, ref g); } catch { }
        return nuevo;
    }
}

// ---- Horas de juego por juego ----
class JuegoInfo
{
    public string Exe, Nombre, Ruta;
    public DateTime Ultima;
    public readonly Dictionary<int, int> Segundos = new Dictionary<int, int>(); // día (aaaammdd) -> segundos
    public int Total { get { int t = 0; foreach (var s in Segundos.Values) t += s; return t; } }
    public int Semana { get { int t = 0, desde = Juegos.Dia(DateTime.Today.AddDays(-6)); foreach (var kv in Segundos) if (kv.Key >= desde) t += kv.Value; return t; } }
    public int Hoy { get { int s; return Segundos.TryGetValue(Juegos.Dia(DateTime.Today), out s) ? s : 0; } }
}

static class Juegos
{
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern int GetWindowThreadProcessId(IntPtr h, out int pid);

    public static readonly Dictionary<string, JuegoInfo> Lista = new Dictionary<string, JuegoInfo>(StringComparer.OrdinalIgnoreCase);
    static bool cargado, cambios;
    static DateTime ultimoGuardado = DateTime.MinValue;

    // Programas que no son juegos (no se cuentan)
    static readonly HashSet<string> excluidos = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "bateriadualsense", "claude", "chrome", "msedge", "firefox", "brave", "opera", "code", "devenv",
        "discord", "spotify", "steam", "steamwebhelper", "epicgameslauncher", "epicwebhelper", "applicationframehost",
        "shellexperiencehost", "searchhost", "startmenuexperiencehost", "lockapp", "textinputhost", "taskmgr", "notepad",
        "whatsapp", "telegram", "obs64", "obs32", "ds4windows", "dsx", "systemsettings", "mmc", "cmd", "powershell", "windowsterminal"
    };

    static string Archivo { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BateriaDualSense", "juegos.txt"); } }
    public static int Dia(DateTime d) { return d.Year * 10000 + d.Month * 100 + d.Day; }

    public static void Cargar()
    {
        if (cargado) return;
        cargado = true;
        try
        {
            if (!File.Exists(Archivo)) return;
            int limite = Dia(DateTime.Today.AddDays(-400));
            foreach (var l in File.ReadAllLines(Archivo))
            {
                var p = l.Split('\t');
                if (p.Length >= 5 && p[0] == "J")
                {
                    long t; long.TryParse(p[4], out t);
                    Lista[p[1]] = new JuegoInfo { Exe = p[1], Nombre = p[2], Ruta = p[3], Ultima = new DateTime(Math.Max(0, t)) };
                }
                else if (p.Length == 4 && p[0] == "S")
                {
                    JuegoInfo j; int d, s;
                    if (Lista.TryGetValue(p[1], out j) && int.TryParse(p[2], out d) && int.TryParse(p[3], out s) && d >= limite) j.Segundos[d] = s;
                }
            }
        }
        catch { }
    }

    public static void Guardar(bool forzar)
    {
        if (!cambios) return;
        if (!forzar && (DateTime.Now - ultimoGuardado).TotalSeconds < 60) return;
        try
        {
            var sb = new StringBuilder();
            foreach (var j in Lista.Values)
            {
                sb.Append("J\t").Append(j.Exe).Append('\t').Append(j.Nombre).Append('\t').Append(j.Ruta).Append('\t').Append(j.Ultima.Ticks).AppendLine();
                foreach (var kv in j.Segundos) sb.Append("S\t").Append(j.Exe).Append('\t').Append(kv.Key).Append('\t').Append(kv.Value).AppendLine();
            }
            Directory.CreateDirectory(Path.GetDirectoryName(Archivo));
            File.WriteAllText(Archivo, sb.ToString());
            cambios = false; ultimoGuardado = DateTime.Now;
        }
        catch { }
    }

    public static void Recargar() { lock (Lista) { Lista.Clear(); cargado = false; Cargar(); } }

    // Programa que está adelante en este momento
    static int ultimoPid; static string ultimoExe, ultimoNombre, ultimaRuta;
    public static string Adelante(out string nombre, out string ruta)
    {
        nombre = null; ruta = null;
        try
        {
            int pid;
            GetWindowThreadProcessId(GetForegroundWindow(), out pid);
            if (pid == 0) return null;
            if (pid == ultimoPid) { nombre = ultimoNombre; ruta = ultimaRuta; return ultimoExe; }
            using (var pr = System.Diagnostics.Process.GetProcessById(pid))
            {
                string exe = pr.ProcessName;
                string r = null, n = null;
                try
                {
                    r = pr.MainModule.FileName;
                    var vi = System.Diagnostics.FileVersionInfo.GetVersionInfo(r);
                    n = !string.IsNullOrWhiteSpace(vi.FileDescription) ? vi.FileDescription : vi.ProductName;
                }
                catch { }
                if (string.IsNullOrWhiteSpace(n)) { try { n = pr.MainWindowTitle; } catch { } }
                if (string.IsNullOrWhiteSpace(n)) n = exe;
                ultimoPid = pid; ultimoExe = exe; ultimoNombre = n.Trim(); ultimaRuta = r;
                nombre = ultimoNombre; ruta = r;
                return exe;
            }
        }
        catch { return null; }
    }

    public static bool EsJuegoPosible(string exe) { return exe != null && !excluidos.Contains(exe); }

    public static void Sumar(string exe, string nombre, string ruta, int segundos)
    {
        Cargar();
        lock (Lista)
        {
            JuegoInfo j;
            if (!Lista.TryGetValue(exe, out j)) { j = new JuegoInfo { Exe = exe, Nombre = nombre, Ruta = ruta }; Lista[exe] = j; }
            if (!string.IsNullOrEmpty(ruta)) j.Ruta = ruta;
            int d = Dia(DateTime.Today), s;
            j.Segundos.TryGetValue(d, out s);
            j.Segundos[d] = s + segundos;
            j.Ultima = DateTime.Now;
            cambios = true;
        }
        Guardar(false);
    }

    public static List<JuegoInfo> Ordenados()
    {
        Cargar();
        lock (Lista)
        {
            var l = new List<JuegoInfo>(Lista.Values);
            l.RemoveAll(j => j.Total < 60);
            l.Sort((a, b) => b.Semana != a.Semana ? b.Semana.CompareTo(a.Semana) : b.Total.CompareTo(a.Total));
            return l;
        }
    }

    // Ícono del juego (para los que no tienen imagen de Steam). Queda guardado en "Imágenes de juegos"
    static readonly Dictionary<string, Image> iconosImg = new Dictionary<string, Image>(StringComparer.OrdinalIgnoreCase);
    public static Image IconoDe(JuegoInfo j)
    {
        Image ic;
        if (iconosImg.TryGetValue(j.Exe, out ic)) return ic;
        ic = null;
        string archivo = Path.Combine(CarpetaImagenes, NombreSeguro(j.Exe) + " (ícono).png");
        try
        {
            if (File.Exists(archivo)) ic = CargarChica(archivo, 32, 32);
            else if (!string.IsNullOrEmpty(j.Ruta) && File.Exists(j.Ruta))
                using (var i = Icon.ExtractAssociatedIcon(j.Ruta))
                {
                    var bmp = i.ToBitmap();
                    try { bmp.Save(archivo, System.Drawing.Imaging.ImageFormat.Png); } catch { }
                    ic = bmp;
                }
        }
        catch { }
        iconosImg[j.Exe] = ic;
        return ic;
    }

    // ---- Imagen del juego sacada de Steam (la misma de la biblioteca) ----
    static readonly Dictionary<string, Image> imagenes = new Dictionary<string, Image>(StringComparer.OrdinalIgnoreCase);
    static List<string> bibliotecas;

    static List<string> BibliotecasSteam()
    {
        if (bibliotecas != null) return bibliotecas;
        bibliotecas = new List<string>();
        try
        {
            string steam = null;
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam")) if (k != null) steam = k.GetValue("SteamPath") as string;
            if (string.IsNullOrEmpty(steam)) return bibliotecas;
            steam = steam.Replace('/', '\\');
            bibliotecas.Add(steam);
            string vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
            if (File.Exists(vdf))
                foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                {
                    string p = m.Groups[1].Value.Replace("\\\\", "\\");
                    if (!bibliotecas.Exists(x => string.Equals(x.TrimEnd('\\'), p.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))) bibliotecas.Add(p);
                }
        }
        catch { }
        return bibliotecas;
    }

    static string SteamPath()
    {
        try { using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam")) { var s = k == null ? null : k.GetValue("SteamPath") as string; return s == null ? null : s.Replace('/', '\\'); } }
        catch { return null; }
    }

    // Carpetas propias al lado del programa (si no se puede escribir ahí, en los datos del usuario)
    static string carpetaImagenes, carpetaIconos;
    public static string CarpetaImagenes { get { return carpetaImagenes ?? (carpetaImagenes = CarpetaPropia("Imágenes de juegos")); } }
    public static string CarpetaIconos { get { return carpetaIconos ?? (carpetaIconos = CarpetaPropia("Íconos")); } }

    public static string CarpetaPropia(string nombre)
    {
        string junto = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), nombre);
        try
        {
            Directory.CreateDirectory(junto);
            string prueba = Path.Combine(junto, ".prueba");
            File.WriteAllText(prueba, ""); File.Delete(prueba);
            return junto;
        }
        catch
        {
            string otra = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BateriaDualSense", nombre);
            try { Directory.CreateDirectory(otra); } catch { }
            return otra;
        }
    }

    static string NombreSeguro(string exe)
    {
        var sb = new StringBuilder();
        foreach (char ch in exe) if (char.IsLetterOrDigit(ch) || ch == ' ' || ch == '.' || ch == '_' || ch == '-') sb.Append(ch);
        return sb.Length > 0 ? sb.ToString() : "juego";
    }

    static Image CargarChica(string archivo, int w, int h)
    {
        using (var ms = new MemoryStream(File.ReadAllBytes(archivo)))   // se copia a memoria: no bloquea el archivo
        using (var orig = Image.FromStream(ms))
        {
            var chica = new Bitmap(w, h);
            using (var g = Graphics.FromImage(chica))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(orig, 0, 0, w, h);
            }
            return chica;
        }
    }

    public static Image ImagenDe(JuegoInfo j)
    {
        Image img;
        if (imagenes.TryGetValue(j.Exe, out img)) return img;
        img = null;
        try
        {
            // 1) La copia guardada en "Imágenes de juegos" (o una imagen que puso el usuario con ese nombre)
            string baseNombre = Path.Combine(CarpetaImagenes, NombreSeguro(j.Exe));
            foreach (var ext in new[] { ".jpg", ".png", ".jpeg" })
                if (File.Exists(baseNombre + ext) && !baseNombre.EndsWith("(ícono)")) { img = CargarChica(baseNombre + ext, 276, 129); imagenes[j.Exe] = img; return img; }

            // 2) La imagen de Steam: se copia a la carpeta para no perderla si se desinstala el juego
            string archivo = BuscarPortadaSteam(j.Ruta);
            if (archivo != null)
            {
                try { File.Copy(archivo, baseNombre + ".jpg", true); } catch { }
            }
            if (archivo != null)
                using (var ms = new MemoryStream(File.ReadAllBytes(archivo)))
                using (var orig = Image.FromStream(ms))
                {
                    // Copia chica para gastar poca memoria
                    var chica = new Bitmap(276, 129);
                    using (var g = Graphics.FromImage(chica))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.DrawImage(orig, 0, 0, 276, 129);
                    }
                    img = chica;
                }
        }
        catch { img = null; }
        imagenes[j.Exe] = img;
        return img;
    }

    static string BuscarPortadaSteam(string rutaExe)
    {
        if (string.IsNullOrEmpty(rutaExe)) return null;
        foreach (var bib in BibliotecasSteam())
        {
            string comun = Path.Combine(bib, "steamapps", "common") + "\\";
            if (!rutaExe.StartsWith(comun, StringComparison.OrdinalIgnoreCase)) continue;
            string resto = rutaExe.Substring(comun.Length);
            int barra = resto.IndexOf('\\');
            string carpeta = barra > 0 ? resto.Substring(0, barra) : resto;
            // ¿Qué número de juego (appid) usa esa carpeta?
            foreach (var acf in Directory.GetFiles(Path.Combine(bib, "steamapps"), "appmanifest_*.acf"))
            {
                string txt = File.ReadAllText(acf);
                var m = Regex.Match(txt, "\"installdir\"\\s+\"([^\"]+)\"");
                if (!m.Success || !string.Equals(m.Groups[1].Value, carpeta, StringComparison.OrdinalIgnoreCase)) continue;
                var id = Regex.Match(txt, "\"appid\"\\s+\"(\\d+)\"");
                if (!id.Success) continue;
                string cache = Path.Combine(SteamPath() ?? bib, "appcache", "librarycache");
                string appid = id.Groups[1].Value;
                string viejo = Path.Combine(cache, appid + "_header.jpg");
                if (File.Exists(viejo)) return viejo;
                string dir = Path.Combine(cache, appid);
                if (Directory.Exists(dir))
                {
                    foreach (var f in Directory.GetFiles(dir, "header*.jpg", SearchOption.AllDirectories)) return f;
                    foreach (var f in Directory.GetFiles(dir, "library_header*.jpg", SearchOption.AllDirectories)) return f;
                    foreach (var f in Directory.GetFiles(dir, "library_hero*.jpg", SearchOption.AllDirectories)) return f;
                }
                return null;
            }
        }
        return null;
    }

    public static string Horas(int segundos)
    {
        int min = segundos / 60;
        if (min < 1) return "menos de 1 min";
        if (min < 60) return min + " min";
        int h = min / 60, m = min % 60;
        return m == 0 ? h + " h" : h + " h " + m + " min";
    }
}

// ---- Copia de seguridad: configuración + historial + horas de juego en un solo archivo ----
static class Copia
{
    const string ClaveApp = @"Software\BateriaDualSense";
    static string Carpeta { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BateriaDualSense"); } }

    public static void Guardar(string archivo)
    {
        Juegos.Guardar(true);
        var sb = new StringBuilder();
        sb.AppendLine("BATERIADUALSENSE-COPIA\t1");
        using (var k = Registry.CurrentUser.OpenSubKey(ClaveApp))
            if (k != null)
                foreach (var n in k.GetValueNames())
                {
                    var v = k.GetValue(n);
                    if (v is int) sb.Append("R\t").Append(n).Append("\ti\t").Append((int)v).AppendLine();
                    else if (v is string) sb.Append("R\t").Append(n).Append("\ts\t").Append(Convert.ToBase64String(Encoding.UTF8.GetBytes((string)v))).AppendLine();
                }
        if (Directory.Exists(Carpeta))
            foreach (var f in Directory.GetFiles(Carpeta))
                sb.Append("F\t").Append(Path.GetFileName(f)).Append('\t').Append(Convert.ToBase64String(File.ReadAllBytes(f))).AppendLine();
        try
        {
            foreach (var f in Directory.GetFiles(Juegos.CarpetaImagenes))
                sb.Append("G\t").Append(Path.GetFileName(f)).Append('\t').Append(Convert.ToBase64String(File.ReadAllBytes(f))).AppendLine();
            foreach (var f in Directory.GetFiles(Juegos.CarpetaIconos))
                sb.Append("I\t").Append(Path.GetFileName(f)).Append('\t').Append(Convert.ToBase64String(File.ReadAllBytes(f))).AppendLine();
        }
        catch { }
        File.WriteAllText(archivo, sb.ToString());
    }

    // Restaura sin borrar nada que no esté en la copia
    public static bool Restaurar(string archivo)
    {
        var lineas = File.ReadAllLines(archivo);
        if (lineas.Length == 0 || !lineas[0].StartsWith("BATERIADUALSENSE-COPIA")) return false;
        Directory.CreateDirectory(Carpeta);
        using (var k = Registry.CurrentUser.CreateSubKey(ClaveApp))
            foreach (var l in lineas)
            {
                var p = l.Split('\t');
                if (p.Length == 4 && p[0] == "R")
                {
                    if (p[2] == "i") { int v; if (int.TryParse(p[3], out v)) k.SetValue(p[1], v); }
                    else k.SetValue(p[1], Encoding.UTF8.GetString(Convert.FromBase64String(p[3])));
                }
                else if (p.Length == 3 && p[0] == "G")
                {
                    string nombre = Path.GetFileName(p[1]);
                    if (nombre.Length > 0) try { File.WriteAllBytes(Path.Combine(Juegos.CarpetaImagenes, nombre), Convert.FromBase64String(p[2])); } catch { }
                }
                else if (p.Length == 3 && p[0] == "I")
                {
                    string nombre = Path.GetFileName(p[1]);
                    if (nombre.Length > 0) try { File.WriteAllBytes(Path.Combine(Juegos.CarpetaIconos, nombre), Convert.FromBase64String(p[2])); } catch { }
                }
                else if (p.Length == 3 && p[0] == "F")
                {
                    string nombre = Path.GetFileName(p[1]);
                    if (nombre.Length > 0) File.WriteAllBytes(Path.Combine(Carpeta, nombre), Convert.FromBase64String(p[2]));
                }
            }
        Historial.Olvidar();
        Juegos.Recargar();
        Botones.Olvidar();
        Cargas.Olvidar();
        return true;
    }
}

// ---- Botones más usados: cuántas veces se apretó cada botón ----
static class Botones
{
    public static readonly string[] Nombres = { "↑", "↓", "←", "→", "△", "○", "✕", "□", "L1", "R1", "L2", "R2", "L3", "R3", "Create", "Options", "PS", "Panel", "Mute" };
    static readonly Dictionary<string, long[]> cuentas = new Dictionary<string, long[]>();
    static readonly Dictionary<string, int> anterior = new Dictionary<string, int>();
    static DateTime ultimoGuardado = DateTime.Now;
    static bool cambios;

    static string Archivo(string clave)
    {
        var sb = new StringBuilder(); foreach (char c in clave) if (char.IsLetterOrDigit(c)) sb.Append(c);
        string n = sb.ToString(); if (n.Length > 40) n = n.Substring(n.Length - 40);
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BateriaDualSense", "botones_" + n + ".txt");
    }

    public static long[] De(string clave)
    {
        long[] c;
        if (cuentas.TryGetValue(clave, out c)) return c;
        c = new long[Nombres.Length];
        try
        {
            string a = Archivo(clave);
            if (File.Exists(a))
            {
                var p = File.ReadAllText(a).Trim().Split(',');
                for (int i = 0; i < Math.Min(p.Length, c.Length); i++) long.TryParse(p[i], out c[i]);
            }
        }
        catch { }
        cuentas[clave] = c;
        return c;
    }

    static int Mascara(DualSense.EnVivo l)
    {
        int hat = l.B0 & 0x0F, b0 = l.B0, b1 = l.B1, b2 = l.B2, m = 0;
        if (hat == 7 || hat == 0 || hat == 1) m |= 1 << 0;
        if (hat == 3 || hat == 4 || hat == 5) m |= 1 << 1;
        if (hat == 5 || hat == 6 || hat == 7) m |= 1 << 2;
        if (hat == 1 || hat == 2 || hat == 3) m |= 1 << 3;
        if ((b0 & 0x80) != 0) m |= 1 << 4; if ((b0 & 0x40) != 0) m |= 1 << 5;
        if ((b0 & 0x20) != 0) m |= 1 << 6; if ((b0 & 0x10) != 0) m |= 1 << 7;
        if ((b1 & 0x01) != 0) m |= 1 << 8; if ((b1 & 0x02) != 0) m |= 1 << 9;
        if (l.L2 > 140) m |= 1 << 10; if (l.R2 > 140) m |= 1 << 11;
        if ((b1 & 0x40) != 0) m |= 1 << 12; if ((b1 & 0x80) != 0) m |= 1 << 13;
        if ((b1 & 0x10) != 0) m |= 1 << 14; if ((b1 & 0x20) != 0) m |= 1 << 15;
        if ((b2 & 0x01) != 0) m |= 1 << 16; if ((b2 & 0x02) != 0) m |= 1 << 17; if ((b2 & 0x04) != 0) m |= 1 << 18;
        return m;
    }

    // Se llama 25 veces por segundo con la última lectura: cuenta cada vez que un botón pasa de suelto a apretado
    public static void Contar(string clave, DualSense.EnVivo l)
    {
        int m = Mascara(l), antes;
        anterior.TryGetValue(clave, out antes);
        anterior[clave] = m;
        int nuevos = m & ~antes;
        if (nuevos == 0) return;
        var c = De(clave);
        for (int i = 0; i < c.Length; i++) if ((nuevos & (1 << i)) != 0) c[i]++;
        cambios = true;
        Guardar(false);
    }

    public static void Guardar(bool forzar)
    {
        if (!cambios || (!forzar && (DateTime.Now - ultimoGuardado).TotalSeconds < 60)) return;
        try
        {
            foreach (var kv in cuentas)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Archivo(kv.Key)));
                File.WriteAllText(Archivo(kv.Key), string.Join(",", Array.ConvertAll(kv.Value, x => x.ToString())));
            }
            cambios = false; ultimoGuardado = DateTime.Now;
        }
        catch { }
    }

    public static void Reiniciar(string clave)
    {
        cuentas[clave] = new long[Nombres.Length];
        try { File.Delete(Archivo(clave)); } catch { }
    }

    public static void Olvidar() { cuentas.Clear(); }
}
// ---- Sonido de los avisos (se genera en memoria, no usa archivos) ----
static class SonidoAviso
{
    static readonly Dictionary<int, byte[]> cache = new Dictionary<int, byte[]>();

    // tipo: 1 suave, 2 alerta
    public static void Sonar(int tipo)
    {
        if (tipo <= 0) return;
        try
        {
            byte[] wav;
            if (!cache.TryGetValue(tipo, out wav)) { wav = Crear(tipo); cache[tipo] = wav; }
            var ms = new MemoryStream(wav);
            new Thread(() => { try { using (var sp = new System.Media.SoundPlayer(ms)) sp.PlaySync(); } catch { } }) { IsBackground = true }.Start();
        }
        catch { }
    }

    static byte[] Crear(int tipo)
    {
        const int tasa = 44100;
        var notas = tipo == 1
            ? new[] { new[] { 880.0, 0.14 }, new[] { 1318.5, 0.22 } }                                   // suave: dos notas
            : new[] { new[] { 1568.0, 0.12 }, new[] { 0, 0.06 }, new[] { 1568.0, 0.12 }, new[] { 0, 0.06 }, new[] { 1568.0, 0.18 } }; // alerta
        var muestras = new List<short>();
        double vol = tipo == 1 ? 9000 : 13000;
        foreach (var n in notas)
        {
            int cant = (int)(tasa * n[1]);
            for (int i = 0; i < cant; i++)
            {
                double env = Math.Min(1, Math.Min(i, cant - i) / (tasa * 0.012));
                muestras.Add(n[0] == 0 ? (short)0 : (short)(Math.Sin(2 * Math.PI * n[0] * i / tasa) * vol * env));
            }
        }
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        int datos = muestras.Count * 2;
        w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + datos); w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(tasa); w.Write(tasa * 2); w.Write((short)2); w.Write((short)16);
        w.Write(Encoding.ASCII.GetBytes("data")); w.Write(datos);
        foreach (var m in muestras) w.Write(m);
        return ms.ToArray();
    }
}

// ---- Al terminar de cargar: suspender o apagar la PC (con 60 segundos para cancelar) ----
class CuentaRegresiva : Form
{
    readonly System.Windows.Forms.Timer reloj = new System.Windows.Forms.Timer { Interval = 1000 };
    int quedan = 60;
    readonly bool apagar;
    readonly Rectangle botonCancelar = new Rectangle(110, 150, 200, 44);
    bool sobre;
    float esc = 1;

    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

    public CuentaRegresiva(bool apagar)
    {
        this.apagar = apagar;
        FormBorderStyle = FormBorderStyle.None; TopMost = true; ShowInTaskbar = false; StartPosition = FormStartPosition.CenterScreen;
        DoubleBuffered = true; BackColor = Color.FromArgb(12, 20, 44); KeyPreview = true;
        using (var g = CreateGraphics()) esc = g.DpiX / 96f;
        Size = new Size((int)(420 * esc), (int)(220 * esc));
        Region = new Region(Dibujo.Redondeado(new RectangleF(0, 0, Width, Height), 16 * esc));
        reloj.Tick += (s, e) =>
        {
            quedan--;
            if (quedan <= 0) { reloj.Stop(); Close(); Ejecutar(); }
            else Invalidate();
        };
    }

    public void Iniciar()
    {
        Show();
        keybd_event(0x12, 0, 0, UIntPtr.Zero); keybd_event(0x12, 0, 2, UIntPtr.Zero);
        SetForegroundWindow(Handle);
        reloj.Start();
        SonidoAviso.Sonar(2);
    }

    void Ejecutar()
    {
        try
        {
            if (apagar) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("shutdown", "/s /t 0") { CreateNoWindow = true, UseShellExecute = false });
            else Application.SetSuspendState(PowerState.Suspend, false, false);
        }
        catch { }
    }

    public void Cancelar() { reloj.Stop(); Close(); }

    protected override void OnKeyDown(KeyEventArgs e) { base.OnKeyDown(e); if (e.KeyCode == Keys.Escape || e.KeyCode == Keys.Enter) Cancelar(); }
    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); bool s = Escalado(botonCancelar).Contains(e.Location); if (s != sobre) { sobre = s; Cursor = s ? Cursors.Hand : Cursors.Default; Invalidate(); } }
    protected override void OnMouseClick(MouseEventArgs e) { base.OnMouseClick(e); if (Escalado(botonCancelar).Contains(e.Location)) Cancelar(); }
    Rectangle Escalado(Rectangle r) { return new Rectangle((int)(r.X * esc), (int)(r.Y * esc), (int)(r.Width * esc), (int)(r.Height * esc)); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.ScaleTransform(esc, esc); g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var p = new Pen(Color.FromArgb(70, 100, 170), 2)) using (var borde = Dibujo.Redondeado(new RectangleF(1, 1, 418, 218), 16)) g.DrawPath(p, borde);
        using (var fT = new Font("Segoe UI", 18, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var fN = new Font("Segoe UI", 40, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var fS = new Font("Segoe UI", 13.5f, GraphicsUnit.Pixel))
        using (var fB = new Font("Segoe UI", 15, FontStyle.Bold, GraphicsUnit.Pixel))
        {
            var fl = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;
            TextRenderer.DrawText(g, "El control terminó de cargar", fT, new Rectangle(0, 18, 420, 28), Color.FromArgb(240, 240, 244), fl);
            TextRenderer.DrawText(g, (apagar ? "La PC se va a apagar en " : "La PC se va a suspender en ") + quedan + " s", fS, new Rectangle(0, 52, 420, 24), Color.FromArgb(148, 162, 196), fl);
            TextRenderer.DrawText(g, quedan.ToString(), fN, new Rectangle(0, 80, 420, 60), Color.FromArgb(255, 190, 70), fl);
            using (var path = Dibujo.Redondeado(botonCancelar, 10))
            using (var b = new SolidBrush(sobre ? Color.FromArgb(40, 150, 255) : Color.FromArgb(0, 112, 235))) g.FillPath(b, path);
            TextRenderer.DrawText(g, "Cancelar (○)", fB, botonCancelar, Color.White, fl);
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e) { reloj.Dispose(); base.OnFormClosed(e); }
}

// ---- Actualizaciones automáticas desde GitHub ----
static class Actualizador
{
    public const string Version = "3.2.0";
    public const string Repo = "EvolucionAAR/bateria-dualsense";
    public static string Nueva, UrlNueva, Estado = "";
    public static bool Buscando, Descargando;

    static int[] Partes(string v)
    {
        var p = (v ?? "0").TrimStart('v', 'V').Split('.');
        var r = new int[3];
        for (int i = 0; i < 3 && i < p.Length; i++) int.TryParse(p[i], out r[i]);
        return r;
    }
    public static bool EsMasNueva(string v)
    {
        var a = Partes(v); var b = Partes(Version);
        for (int i = 0; i < 3; i++) if (a[i] != b[i]) return a[i] > b[i];
        return false;
    }

    // Los archivos se leen directo del repositorio: version.txt (número) y BateriaDualSense.exe (el programa)
    static string Raw(string archivo) { return "https://raw.githubusercontent.com/" + Repo + "/main/" + archivo; }

    // Devuelve true si hay una versión nueva
    public static bool Buscar()
    {
        Buscando = true;
        try
        {
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; // conexión segura (TLS 1.2)
            using (var wc = new WebClient())
            {
                wc.Headers.Add("User-Agent", "BateriaDualSense");
                wc.Headers.Add("Cache-Control", "no-cache");
                string v = wc.DownloadString(Raw("version.txt") + "?t=" + DateTime.UtcNow.Ticks).Trim();
                if (!Regex.IsMatch(v, @"^\d+\.\d+\.\d+$")) { Estado = "No se pudo leer la versión publicada."; return false; }
                if (EsMasNueva(v))
                {
                    Nueva = v; UrlNueva = Raw("BateriaDualSense.exe") + "?v=" + v;
                    Estado = "Hay una versión nueva: " + Nueva;
                    return true;
                }
                Nueva = null; Estado = "Estás usando la última versión.";
                return false;
            }
        }
        catch (WebException ex)
        {
            var r = ex.Response as HttpWebResponse;
            Estado = r != null && r.StatusCode == HttpStatusCode.NotFound
                ? "Todavía no hay versiones publicadas en internet."
                : "No se pudo buscar (¿sin internet?).";
            return false;
        }
        catch { Estado = "No se pudo buscar (¿sin internet?)."; return false; }
        finally { Buscando = false; }
    }

    // Descarga la versión nueva, la pone en lugar de la actual y reinicia el programa
    public static bool Actualizar()
    {
        if (UrlNueva == null) return false;
        Descargando = true;
        try
        {
            string exe = Application.ExecutablePath, dir = Path.GetDirectoryName(exe);
            string nuevo = Path.Combine(dir, "BateriaDualSense.nuevo.exe"), viejo = Path.Combine(dir, "BateriaDualSense.viejo.exe");
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;
            using (var wc = new WebClient()) { wc.Headers.Add("User-Agent", "BateriaDualSense"); wc.DownloadFile(UrlNueva, nuevo); }
            if (new FileInfo(nuevo).Length < 50000) { File.Delete(nuevo); Estado = "La descarga salió incompleta. Probá de nuevo."; return false; }
            if (File.Exists(viejo)) File.Delete(viejo);
            File.Move(exe, viejo);          // Windows permite renombrar el programa aunque esté abierto
            File.Move(nuevo, exe);
            System.Diagnostics.Process.Start(exe, "--actualizado");
            return true;
        }
        catch { Estado = "No se pudo actualizar. Probá de nuevo más tarde."; return false; }
        finally { Descargando = false; }
    }

    // Al arrancar la versión nueva: borrar la anterior
    public static void Limpiar()
    {
        try { string v = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "BateriaDualSense.viejo.exe"); if (File.Exists(v)) File.Delete(v); } catch { }
    }
}

// ---- Registro de cada carga: puerto, cuánto tardó y cuánto cargó ----
class Carga { public DateTime Inicio, Fin; public int Desde, Hasta; public string Puerto; }

static class Cargas
{
    static readonly Dictionary<string, List<Carga>> datos = new Dictionary<string, List<Carga>>();
    static readonly Dictionary<string, Carga> enCurso = new Dictionary<string, Carga>();

    static string Archivo(string clave)
    {
        var sb = new StringBuilder(); foreach (char c in clave) if (char.IsLetterOrDigit(c)) sb.Append(c);
        string n = sb.ToString(); if (n.Length > 40) n = n.Substring(n.Length - 40);
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BateriaDualSense", "cargas_" + n + ".txt");
    }

    public static List<Carga> De(string clave)
    {
        List<Carga> l;
        if (datos.TryGetValue(clave, out l)) return l;
        l = new List<Carga>();
        try
        {
            if (File.Exists(Archivo(clave)))
                foreach (var linea in File.ReadAllLines(Archivo(clave)))
                {
                    var p = linea.Split(';');
                    if (p.Length != 5) continue;
                    long a, b; int d, h;
                    if (long.TryParse(p[0], out a) && long.TryParse(p[1], out b) && int.TryParse(p[2], out d) && int.TryParse(p[3], out h))
                        l.Add(new Carga { Inicio = new DateTime(a), Fin = new DateTime(b), Desde = d, Hasta = h, Puerto = p[4] });
                }
        }
        catch { }
        datos[clave] = l;
        return l;
    }

    // Se llama en cada lectura del control
    public static void Registrar(string clave, bool conectado, bool cargando, bool lleno, int porcentaje, string puerto)
    {
        Carga c;
        enCurso.TryGetValue(clave, out c);
        bool carga = conectado && (cargando || lleno);
        if (carga && c == null && !lleno) { enCurso[clave] = new Carga { Inicio = DateTime.Now, Desde = porcentaje, Puerto = puerto ?? "Cable USB" }; return; }
        if (c == null) return;
        if (carga && !lleno) { c.Hasta = porcentaje; return; }
        // Terminó (se llenó o se desenchufó): guardar si cargó al menos un 20%
        c.Fin = DateTime.Now; c.Hasta = lleno ? 100 : Math.Max(c.Hasta, porcentaje);
        enCurso.Remove(clave);
        if (c.Hasta - c.Desde >= 20 && (c.Fin - c.Inicio).TotalMinutes >= 10)
        {
            De(clave).Add(c);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Archivo(clave)));
                File.AppendAllText(Archivo(clave), c.Inicio.Ticks + ";" + c.Fin.Ticks + ";" + c.Desde + ";" + c.Hasta + ";" + c.Puerto + Environment.NewLine);
            }
            catch { }
        }
    }

    public static Carga Actual(string clave) { Carga c; enCurso.TryGetValue(clave, out c); return c; }

    // Minutos que tardaría una carga de 0 a 100% (promedio), por puerto o de todas
    public static double MinutosCompleta(IEnumerable<Carga> l, out int cant)
    {
        double pts = 0, min = 0; cant = 0;
        foreach (var c in l) { pts += c.Hasta - c.Desde; min += (c.Fin - c.Inicio).TotalMinutes; cant++; }
        return pts > 0 ? min / pts * 100 : 0;
    }

    public static void Olvidar() { datos.Clear(); }
}


// ---- Novedades de cada versión (se muestran en Configuración → Datos) ----
static class Novedades
{
    public static readonly string[] Versiones = { "3.2.0", "3.1.9", "3.1.8", "3.1.7", "3.1.6", "3.1.5", "3.1.4", "3.1.3", "3.1.2", "3.1.1", "3.1.0", "3.0.9", "3.0.8", "3.0.7", "3.0.6", "3.0.5", "3.0.4", "3.0.3", "3.0.2", "3.0.1", "3.0.0", "2.9.6", "2.9.5", "2.9.4", "2.9.3", "2.9.2", "2.9.1", "2.9.0", "2.8.1", "2.8.0" };
    public static readonly string[][] Notas =
    {
        new[] {
            "Rocket League: lee los puntos aunque el ícono de al lado se mezcle.",
            "Ya no cambia a 1v1 por error cuando se fueron jugadores.",
            "Con eso la animación de puntos aparece en cada partida.",
            "Se borró otra vez el 1v1 equivocado."
        },
        new[] {
            "Rocket League: el modo (1v1, 2v2, 3v3) se cuenta mejor.",
            "Si no puede leer el +/−, lo calcula con la partida anterior.",
            "Si la tabla todavía no apareció, reintenta cada 2 segundos.",
            "Se borró un 1v1 equivocado que guardaban las versiones anteriores."
        },
        new[] {
            "Si estás jugando, la ventana no se abre sola encima del juego.",
            "En su lugar llega una notificación: tocándola se abre."
        },
        new[] {
            "Rocket League: animación al ganar o perder puntos.",
            "El número cuenta hasta el nuevo y sube el +/− en verde o rojo.",
            "Se puede probar con los botones −10 / +10 de En el juego."
        },
        new[] {
            "Estilo Lista: se agranda solo para que ningún texto se corte.",
            "Rocket League: lo que falta para subir va en su propia fila.",
            "El nombre del juego se muestra sin \"(64-bit, DX11...)\"."
        },
        new[] {
            "Rocket League: reconoce también la pantalla de \"Nivel actual\".",
            "Rocket League: entiende \"DIVISIÓN\" aunque se lea medio mal.",
            "Rocket League: apenas ve tu rango, busca la tabla cada segundo.",
            "Arreglado: Gran Campeón se leía como Campeón."
        },
        new[] {
            "Aviso de versión nueva: cartel de la app y notificación de Windows.",
            "Busca versiones nuevas cada 20 minutos (antes, una vez por día).",
            "Rocket League: avisa si el juego está en pantalla completa exclusiva.",
            "Rocket League: guarda un registro para encontrar problemas de lectura."
        },
        new[] {
            "Al abrir el programa se abre la ventana (al prender la PC, no).",
            "Si ya estaba abierto y lo abrís otra vez, la ventana pasa adelante.",
            "Si los widgets estaban visibles al cerrar, vuelven a aparecer."
        },
        new[] {
            "Arreglado: textos corridos en el panel rápido achicado."
        },
        new[] {
            "Arreglado: el panel rápido se iba subiendo solo.",
            "Panel rápido: nueva opción Rango de Rocket League en los widgets."
        },
        new[] {
            "Rocket League: lee sola tus puntos y tu rango al terminar la partida.",
            "El widget muestra tus puntos, el +/− y cuánto falta para subir.",
            "Si lee mal, corregí los puntos en Configuración → En el juego."
        },
        new[] {
            "Nuevo widget: tu rango de Rocket League, con trofeo del color del rango.",
            "Se elige en En el juego: modo (1v1, 2v2 o 3v3), rango y división.",
            "Cada modo guarda su propio rango."
        },
        new[] {
            "Menú de la tarjeta del control: nueva opción Al terminar de cargar.",
            "Nueva acción: apagar el control cuando se llena (por Bluetooth).",
            "También está en el panel rápido, en el menú del ícono y en Configuración."
        },
        new[] {
            "Panel rápido: con los widgets visibles, debajo aparecen sus opciones.",
            "Se prenden y apagan ahí mismo: hora, clima, recursos de la PC, dólar y tiempo de juego.",
            "También se cambia el estilo de los widgets con ← y →."
        },
        new[] {
            "Panel rápido: cada opción tiene su dibujito para encontrarla más rápido.",
            "La batería sobre el juego ahora se llama Widgets sobre el juego, en toda la app."
        },
        new[] {
            "La batería sobre el juego muestra 10 barritas de rojo a verde.",
            "La hora lleva el clima al lado, en la misma tarjeta (si el clima está prendido).",
            "Panel rápido: △ muestra u oculta la batería y □ encuentra el control, al instante.",
            "Panel rápido: mantener ↑ o ↓ recorre la lista más rápido."
        },
        new[] {
            "Arreglado: Create + △ no mostraba la batería en el juego si los demás atajos estaban apagados.",
            "Ahora Create + △ y Create + Options funcionan siempre."
        },
        new[] {
            "Los atajos del control ahora usan el botón Create en vez de PS.",
            "Así no se cruzan con Steam, que con PS puede apagar el control.",
            "Ejemplos: Create + △ muestra la batería en el juego; Create + Options, el panel."
        },
        new[] {
            "Arreglado: el aviso de carga lenta aparecía aunque el control cargara bien.",
            "Ahora solo avisa si empezó con poca batería, pasó 1 hora y subió mucho menos de lo normal.",
            "Los avisos ya no cortan el texto: si es largo, se muestran en dos líneas."
        },
        new[] {
            "Arreglado: al enchufar el control, a veces saltaba a 100% al instante.",
            "Ahora muestra la batería real mientras carga y llega a 100% cuando de verdad se llena."
        },
        new[] {
            "Nuevo diseño estilo PlayStation: azul noche, brillos suaves y detalles en blanco.",
            "Menú más simple, con los dispositivos agrupados por tipo.",
            "Íconos nuevos en toda la app, del mismo estilo que los widgets.",
            "Configuración reordenada: pestaña En el juego, y Control con atajos y perfiles.",
            "Detalles pulidos: textos completos, recuadros a medida y botones más claros."
        },
        new[] {
            "La batería sobre el juego se ve como mini widgets, con íconos y colores.",
            "Cuatro estilos a elección: Lista, Tarjetas, Cristal y Píldoras.",
            "Cada tipo de dato tiene su color: básicos, juego, internet y PC.",
            "El estilo se elige en Configuración → En el juego."
        },
        new[] {
            "Batería sobre el juego: se elige qué datos muestra.",
            "Nuevos: fecha, total jugado hoy, cronómetro de la partida y próxima pausa.",
            "De internet: clima, dólar (blue, oficial o MEP), una acción y bitcoin.",
            "De la PC: temperatura, ping, velocidad de descarga y batería de notebook."
        },
        new[] {
            "La batería sobre el juego ahora puede mostrar más datos.",
            "Hora, tiempo restante, tiempo jugado hoy, CPU y RAM, y otros aparatos.",
            "Se eligen en Configuración → En el juego."
        },
        new[] {
            "Arreglado: al minimizar y volver a abrir, la ventana aparecía corrida.",
            "Si la ventana queda en parte fuera de la pantalla, vuelve sola adentro.",
            "Novedades muestra 4 versiones a la vez, con flechas para ver las anteriores."
        },
        new[] {
            "Si el control se desconecta, queda en la lista en gris y dice Desconectado.",
            "Muestra la última batería que tenía y cuándo se lo vio por última vez.",
            "Desde su botón de opciones podés sacarlo de la lista."
        },
        new[] {
            "Al actualizar, el programa se vuelve a abrir con la ventana a la vista.",
            "Esa ventana se abre directo en Novedades, para ver qué cambió."
        },
        new[] {
            "Arriba se ve si el Bluetooth de la PC está encendido, con un interruptor.",
            "Botón de opciones en cada tarjeta: buscar, apagar, ver detalles y quitar.",
            "Antes de quitar un aparato de Bluetooth, la app te pide confirmación.",
            "Nueva sección Novedades para ver qué trae cada versión.",
            "Actualizaciones: avisa claro si todavía no hay versiones publicadas."
        },
        new[] {
            "Arreglado: el joystick no aparecía ni por cable ni por Bluetooth.",
            "Arreglado: el menú del clic derecho en el ícono no se abría."
        },
        new[] {
            "Si una pantalla falla, ya no aparece una cruz roja: vuelve sola al inicio.",
            "Registro de errores para encontrar los problemas más rápido.",
            "Colores del ícono de la barra según la batería, a tu gusto."
        }
    };
}
// ---- Panel rápido: se abre con PS + Options encima de todo y se maneja con el control ----
static class Parlantes
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class Enumerador { }
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flujo, int estado, out IntPtr lista);
        [PreserveSig] int GetDefaultAudioEndpoint(int flujo, int rol, out IMMDevice disp);
    }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice { [PreserveSig] int Activate(ref Guid iid, int ctx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o); }
    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr p);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr p);
        [PreserveSig] int GetChannelCount(out uint c);
        [PreserveSig] int SetMasterVolumeLevel(float l, ref Guid g);
        [PreserveSig] int SetMasterVolumeLevelScalar(float l, ref Guid g);
        [PreserveSig] int GetMasterVolumeLevel(out float l);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float l);
    }
    static IAudioEndpointVolume Vol()
    {
        var en = (IMMDeviceEnumerator)new Enumerador();
        IMMDevice d;
        if (en.GetDefaultAudioEndpoint(0 /* reproducción */, 0, out d) != 0 || d == null) return null;
        var iid = typeof(IAudioEndpointVolume).GUID; object o;
        if (d.Activate(ref iid, 23, IntPtr.Zero, out o) != 0) return null;
        return o as IAudioEndpointVolume;
    }
    public static int Leer() { try { var v = Vol(); float f; return v != null && v.GetMasterVolumeLevelScalar(out f) == 0 ? (int)Math.Round(f * 100) : -1; } catch { return -1; } }
    public static void Poner(int porc) { try { var v = Vol(); var g = Guid.Empty; if (v != null) v.SetMasterVolumeLevelScalar(Math.Max(0, Math.Min(100, porc)) / 100f, ref g); } catch { } }
}

class PanelRapido : Form
{
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int val, int size);

    readonly AppBandeja app;
    IntPtr anterior;
    int sel = 0;   // posición en Filas()
    float esc = 1, escBase = 1;
    // Si el panel no entra en la pantalla (pantallas bajitas), se achica para que entre entero
    void Escala(Rectangle pant)
    {
        int h = AltoTotal();
        esc = Math.Min(escBase, (pant.Height - 24) / (float)h);
    }
    DateTime confirmarApagar = DateTime.MinValue;
    string mensaje; DateTime mensajeHasta;

    // Opciones del panel (la 0 es el encabezado con la batería)
    enum Op { Perfil = 1, Luz, Ahorro, Cartel, Volumen, Buscar, AlCargar, Apagar, Abrir, Cerrar }
    // Debajo de "Widgets sobre el juego", cuando están visibles, aparecen sus opciones (códigos 100 + n)
    const int Sub = 100;
    static readonly string[] SubNombres = { "Hora", "Clima", "Recursos de la PC", "Dólar", "Tiempo de juego", "Rango de Rocket League", "Estilo" };
    static readonly string[] SubClaves = { "CF_Hora", "CF_Clima", "CF_PC", "CF_Dolar", "CF_Juego", "CF_RL", "CF_Estilo" };
    static readonly string[] SubIconos = { "\uF017", "\uF6C4", "\uF2DB", "\uF53A", "\uF11B", "\uF091", "\uF009" };
    const int KEstilo = 6;   // la última opción (Estilo) no es interruptor: cambia con ‹ ›
    const int AltoFila = 44, AltoSub = 34;

    // Filas que se ven ahora, en orden
    List<int> Filas()
    {
        var l = new List<int>();
        for (int i = 1; i <= 10; i++)
        {
            l.Add(i);
            if (i == (int)Op.Cartel && app.CartelVisible) for (int k = 0; k < SubNombres.Length; k++) l.Add(Sub + k);
        }
        return l;
    }
    int Actual() { var l = Filas(); sel = Math.Max(0, Math.Min(sel, l.Count - 1)); return l[sel]; }
    void ElegirCodigo(int codigo) { int i = Filas().IndexOf(codigo); if (i >= 0) sel = i; }
    static readonly string[] OpcionesCargar = { "Nada", "Suspender PC", "Apagar PC", "Apagar control" };
    static readonly int[] Luces = { -1, -2, 0xFF0000, 0xFF6A00, 0xFFD000, 0x00FF40, 0x00D0FF, 0x0040FF, 0x8A00FF, 0xFF00A0 };
    static readonly string[] NombresLuces = { "Original", "Según batería", "Rojo", "Naranja", "Amarillo", "Verde", "Celeste", "Azul", "Violeta", "Rosa" };

    public PanelRapido(AppBandeja app)
    {
        this.app = app;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        KeyPreview = true;
        DoubleBuffered = true;
        BackColor = Color.FromArgb(12, 20, 44);   // azul noche, estilo PlayStation
        using (var g = CreateGraphics()) esc = escBase = g.DpiX / 96f;
        Size = new Size((int)(440 * esc), (int)(AltoTotal() * esc));
        var reloj = new System.Windows.Forms.Timer { Interval = 500 };
        reloj.Tick += (s, e) => { if (Visible) AjustarTamano(); Invalidate(); };   // refrescar batería, volumen y filas
        reloj.Start();
        FormClosed += (s, e) => reloj.Dispose();
    }

    int AltoTotal()
    {
        int h = 0; foreach (int c in Filas()) h += c >= Sub ? AltoSub : AltoFila;
        return 66 + Math.Max(1, Controles().Count) * 30 + 12 + h + 46;
    }

    // Si aparecen o desaparecen filas, el panel cambia de alto (queda centrado)
    void AjustarTamano()
    {
        var pant = Screen.FromHandle(Handle).Bounds;
        Escala(pant);
        int alto = (int)(AltoTotal() * esc), ancho = (int)(440 * esc);
        if (alto == Height && ancho == Width) return;
        int centro = Top + Height / 2;
        Size = new Size(ancho, alto);
        // Que quede centrado donde estaba, pero siempre adentro de la pantalla (antes se iba subiendo solo)
        Location = new Point(pant.X + (pant.Width - Width) / 2, Math.Max(pant.Y + 8, Math.Min(pant.Bottom - Height - 8, centro - Height / 2)));
        var vieja = Region;
        using (var forma = Dibujo.Redondeado(new RectangleF(0, 0, Width, Height), 16 * esc)) Region = new Region(forma);
        if (vieja != null) vieja.Dispose();
    }
    List<Dispositivo> Controles() { return app.Ultimos.FindAll(d => d.EsDualSense); }

    public void Abrir()
    {
        anterior = GetForegroundWindow();
        var pant = Screen.FromHandle(anterior).Bounds;
        Escala(pant);
        Size = new Size((int)(440 * esc), (int)(AltoTotal() * esc));
        Location = new Point(pant.X + (pant.Width - Width) / 2, pant.Y + (pant.Height - Height) / 2);
        var viejaRegion = Region;
        using (var forma = Dibujo.Redondeado(new RectangleF(0, 0, Width, Height), 16 * esc)) Region = new Region(forma);
        if (viejaRegion != null) viejaRegion.Dispose();
        Show();
        // Windows no deja tomar el foco desde un programa en segundo plano: tocar Alt lo habilita
        keybd_event(0x12, 0, 0, UIntPtr.Zero); keybd_event(0x12, 0, 2, UIntPtr.Zero);
        SetForegroundWindow(Handle);
        Activate();
        sel = 0;
        Invalidate();
    }

    public void Cerrar()
    {
        Hide();
        if (anterior != IntPtr.Zero) { keybd_event(0x12, 0, 0, UIntPtr.Zero); keybd_event(0x12, 0, 2, UIntPtr.Zero); SetForegroundWindow(anterior); }
    }

    // ---- Botones del control (los manda el programa 25 veces por segundo) ----
    public void Boton(string cual)
    {
        if (!Visible) return;
        switch (cual)
        {
            case "arriba": { int n = Filas().Count; sel = sel <= 0 ? n - 1 : sel - 1; break; }
            case "abajo": { int n = Filas().Count; sel = sel >= n - 1 ? 0 : sel + 1; break; }
            case "izq": Cambiar(-1); break;
            case "der": Cambiar(+1); break;
            case "x": Elegir(); break;
            case "o": Cerrar(); return;
            case "triangulo":
            {
                int antes = Actual();
                app.AlternarCartel(); Aviso(app.CartelVisible ? "Widgets sobre el juego: visibles" : "Widgets sobre el juego: ocultos");
                if (antes >= Sub) antes = (int)Op.Cartel;   // si estaba en una opción que se oculta, queda en Widgets
                ElegirCodigo(antes); AjustarTamano();
                break;
            }
            case "cuadrado": foreach (var d in Controles()) app.Buscar(d.Clave); Aviso("El control vibra y parpadea"); break;
        }
        Invalidate();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Up) Boton("arriba"); else if (e.KeyCode == Keys.Down) Boton("abajo");
        else if (e.KeyCode == Keys.Left) Boton("izq"); else if (e.KeyCode == Keys.Right) Boton("der");
        else if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space) Boton("x");
        else if (e.KeyCode == Keys.Escape) Boton("o");
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        int y = (int)(e.Y / esc);
        int ini = 66 + Math.Max(1, Controles().Count) * 30 + 12;
        var l = Filas(); int yy = ini;
        for (int i = 0; i < l.Count; i++)
        {
            int h = l[i] >= Sub ? AltoSub : AltoFila;
            if (y >= yy && y < yy + h)
            {
                sel = i;
                float x = e.X / esc; int c = l[i];
                if ((c == (int)Op.Perfil || c == (int)Op.Luz || c == (int)Op.Volumen || c == (int)Op.AlCargar || c == Sub + KEstilo) && x > 230) Cambiar(x > 380 ? +1 : x < 260 ? -1 : +1);
                else Elegir();
                Invalidate();
                break;
            }
            yy += h;
        }
    }

    void Aviso(string t) { mensaje = t; mensajeHasta = DateTime.Now.AddSeconds(2.5); }

    void Cambiar(int dir)
    {
        var ctl = Controles();
        int cod = Actual();
        if (cod == Sub + KEstilo)   // estilo de los widgets
        {
            int n = Widgets.Estilos.Length, e = AppBandeja.LeerInt("CF_Estilo", 1);
            AppBandeja.GuardarInt("CF_Estilo", ((e + dir) % n + n) % n);
            return;
        }
        if (cod >= Sub) { Elegir(); return; }
        switch ((Op)cod)
        {
            case Op.Perfil:
            {
                var l = AppBandeja.LeerPerfiles();
                if (l.Count == 0) { Aviso("Creá perfiles en Configuración → Perfiles"); return; }
                int act = AppBandeja.LeerInt("PerfilActivo", -1);
                app.UsarPerfil(((act + dir) % l.Count + l.Count) % l.Count);
                break;
            }
            case Op.Luz:
            {
                if (ctl.Count == 0) return;
                int i = Array.IndexOf(Luces, AppBandeja.LeerColor(ctl[0].Clave)); if (i < 0) i = 0;
                int nuevo = Luces[((i + dir) % Luces.Length + Luces.Length) % Luces.Length];
                foreach (var d in ctl) AppBandeja.GuardarColor(d.Clave, nuevo);
                app.ReaplicarTodas();
                break;
            }
            case Op.Volumen:
            {
                int v = Parlantes.Leer(); if (v < 0) return;
                Parlantes.Poner(v + dir * 5);
                break;
            }
            case Op.AlCargar:
                AppBandeja.GuardarInt("AlCargar", ((AppBandeja.LeerInt("AlCargar", 0) + dir) % 4 + 4) % 4);
                break;
            default: Elegir(); break;
        }
    }

    void Elegir()
    {
        var ctl = Controles();
        int cod = Actual();
        if (cod >= Sub)
        {
            int k = cod - Sub;
            if (k == KEstilo) { Cambiar(+1); return; }
            int pred = k == 0 ? 1 : 0;
            bool on = AppBandeja.LeerInt(SubClaves[k], pred) != 0;
            AppBandeja.GuardarInt(SubClaves[k], on ? 0 : 1);
            Aviso(SubNombres[k] + (on ? ": oculto" : ": visible"));
            return;
        }
        switch ((Op)cod)
        {
            case Op.Perfil: case Op.Luz: case Op.Volumen: case Op.AlCargar: Cambiar(+1); break;
            case Op.Ahorro:
                if (ctl.Count == 0) return;
                bool nuevo = !AppBandeja.LeerAhorro(ctl[0].Clave);
                foreach (var d in ctl) AppBandeja.GuardarAhorro(d.Clave, nuevo);
                app.ReaplicarTodas();
                break;
            case Op.Cartel: Boton("triangulo"); return;
            case Op.Buscar: foreach (var d in ctl) app.Buscar(d.Clave); Aviso("El control vibra y parpadea"); break;
            case Op.Apagar:
            {
                var bt = ctl.Find(d => app.EsBluetooth(d.Clave));
                if (bt == null) { Aviso("Solo se puede apagar por Bluetooth"); return; }
                if ((DateTime.Now - confirmarApagar).TotalSeconds < 4) { Cerrar(); app.ApagarControl(bt.Clave); }
                else { confirmarApagar = DateTime.Now; Aviso("Tocá ✕ otra vez para apagarlo"); }
                break;
            }
            case Op.Abrir: Cerrar(); app.AbrirVentanaPublica(); break;
            case Op.Cerrar: Cerrar(); break;
        }
    }

    // ---- Dibujo ----
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.ScaleTransform(esc, esc);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        Color texto = Color.FromArgb(246, 248, 255), gris = Color.FromArgb(148, 162, 196), azul = Color.FromArgb(0, 112, 235), verde = Color.FromArgb(52, 210, 120), rojo = Color.FromArgb(255, 86, 96);
        using (var fT = new Font("Segoe UI", 18, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var fN = new Font("Segoe UI", 14.5f, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var fR = new Font("Segoe UI", 14, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var fS = new Font("Segoe UI", 12.5f, FontStyle.Regular, GraphicsUnit.Pixel))
        {
            using (var p = new Pen(Color.FromArgb(70, 100, 170), 2)) using (var borde = Dibujo.Redondeado(new RectangleF(1, 1, 438, AltoTotal() - 2), 16)) g.DrawPath(p, borde);
            T(g, "Panel rápido", fT, texto, new Rectangle(22, 16, 300, 28), false);
            T(g, "Create + Options", fS, gris, new Rectangle(240, 18, 178, 24), true, true);

            // Batería de cada control
            int y = 58;
            var ctl = Controles();
            if (ctl.Count == 0) { T(g, "No hay controles conectados", fR, gris, new Rectangle(22, y, 380, 26), false); y += 30; }
            foreach (var d in ctl)
            {
                bool baja = !d.Cargando && !d.Lleno && d.Porcentaje < 20;
                Color c = baja ? rojo : (d.Cargando || d.Lleno) ? verde : azul;
                using (var p = new Pen(gris, 1.6f)) g.DrawRectangle(p, 22, y + 7, 26, 13);
                using (var b = new SolidBrush(gris)) g.FillRectangle(b, 49, y + 11, 3, 5);
                using (var b = new SolidBrush(c)) g.FillRectangle(b, 24.5f, y + 9.5f, 21 * Math.Max(0.08f, d.Porcentaje / 100f), 8);
                T(g, d.Nombre, fN, texto, new Rectangle(62, y, 200, 26), false);
                T(g, d.Porcentaje + "%" + (d.Cargando && !d.Lleno ? " · cargando" : ""), fR, baja ? rojo : texto, new Rectangle(200, y, 218, 26), true, true);
                y += 30;
            }
            y += 12;

            // Opciones
            var primero = ctl.Count > 0 ? ctl[0] : null;
            var perfiles = AppBandeja.LeerPerfiles(); int act = AppBandeja.LeerInt("PerfilActivo", -1);
            int col = primero == null ? -1 : AppBandeja.LeerColor(primero.Clave);
            int iLuz = Math.Max(0, Array.IndexOf(Luces, col));
            int vol = Parlantes.Leer();
            var filas = new[]
            {
                new[] { "Perfil", perfiles.Count == 0 ? "Sin perfiles" : act >= 0 && act < perfiles.Count ? perfiles[act].Nombre : "Ninguno", "<>" },
                new[] { "Luz del control", NombresLuces[iLuz], "<>" },
                new[] { "Modo ahorro", primero != null && AppBandeja.LeerAhorro(primero.Clave) ? "Activado" : "Desactivado", "" },
                new[] { "Widgets sobre el juego", (app.CartelVisible ? "Visibles" : "Ocultos") + "  ·  △", "" },
                new[] { "Volumen de la PC", vol < 0 ? "–" : vol + "%", "<>" },
                new[] { "Encontrar el control", "Vibra y parpadea  ·  □", "" },
                new[] { "Al terminar de cargar", OpcionesCargar[Math.Max(0, Math.Min(3, AppBandeja.LeerInt("AlCargar", 0)))], "<>" },
                new[] { "Apagar el control", "Solo Bluetooth", "" },
                new[] { "Abrir el programa", "", "" },
                new[] { "Cerrar el panel", "○", "" },
            };
            var lista = Filas();
            int actual = Actual();
            Color oscuro = Color.FromArgb(10, 16, 36);   // sobre la fila blanca elegida
            foreach (int cod in lista)
            {
                bool s = cod == actual;
                if (cod >= Sub)
                {
                    // Opción de los widgets: más chica y corrida a la derecha, con su interruptor
                    int k = cod - Sub;
                    var rs = new Rectangle(40, y, 388, AltoSub - 4);
                    if (s)
                        using (var path = Dibujo.Redondeado(rs, 8))
                        {
                            using (var b = new SolidBrush(Color.FromArgb(235, 245, 248, 255))) g.FillPath(b, path);
                            using (var pe = new Pen(Color.White, 2)) g.DrawPath(pe, path);
                        }
                    else using (var pe = new Pen(Color.FromArgb(60, 110, 165, 255), 2)) g.DrawLine(pe, 30, y + 2, 30, y + AltoSub - 6);   // guía: son parte de Widgets
                    Iconos.Dibujar(g, SubIconos[k], 13, s ? oscuro : Color.FromArgb(40, 205, 175), new RectangleF(rs.X + 10, rs.Y, 20, rs.Height));
                    T(g, SubNombres[k], fS, s ? oscuro : texto, new Rectangle(rs.X + 38, rs.Y, 200, rs.Height), false);
                    if (k == KEstilo)
                    {
                        int est = Math.Max(0, Math.Min(Widgets.Estilos.Length - 1, AppBandeja.LeerInt("CF_Estilo", 1)));
                        T(g, "‹  " + Widgets.Estilos[est] + "  ›", fS, s ? oscuro : gris, new Rectangle(rs.X + 180, rs.Y, rs.Width - 192, rs.Height), true, true);
                    }
                    else
                    {
                        bool on = AppBandeja.LeerInt(SubClaves[k], k == 0 ? 1 : 0) != 0;
                        var sw = new RectangleF(rs.Right - 12 - 34, rs.Y + (rs.Height - 18) / 2f, 34, 18);
                        using (var path = Dibujo.Redondeado(sw, 9))
                        {
                            using (var b = new SolidBrush(on ? azul : Color.FromArgb(38, 54, 98))) g.FillPath(b, path);
                            if (!on) using (var pe = new Pen(Color.FromArgb(90, 110, 160))) g.DrawPath(pe, path);
                        }
                        float cx = on ? sw.Right - 15 : sw.X + 3;
                        using (var b = new SolidBrush(Color.White)) g.FillEllipse(b, cx, sw.Y + 3, 12, 12);
                    }
                    y += AltoSub;
                    continue;
                }
                int i = cod - 1;
                var r = new Rectangle(12, y, 416, 40);
                if (s)
                    using (var path = Dibujo.Redondeado(r, 9))
                    {
                        using (var b = new SolidBrush(Color.FromArgb(235, 245, 248, 255))) g.FillPath(b, path);
                        using (var pe = new Pen(Color.White, 2)) g.DrawPath(pe, path);
                    }
                // Dibujito de cada opción, para encontrarla más rápido
                Iconos.Dibujar(g, IconosFilas[Math.Min(i, IconosFilas.Length - 1)], 15, s ? oscuro : Color.FromArgb(110, 165, 255), new RectangleF(r.X + 12, r.Y, 22, r.Height));
                T(g, filas[i][0], fN, s ? oscuro : texto, new Rectangle(r.X + 42, r.Y, 200, r.Height), false);
                string val = filas[i][1];
                if (filas[i][2] == "<>") val = "‹  " + val + "  ›";
                T(g, val, fR, s ? oscuro : gris, new Rectangle(r.X + 200, r.Y, r.Width - 214, r.Height), true, true);
                if (cod == (int)Op.Luz && col >= 0)
                    using (var b = new SolidBrush(Color.FromArgb(255, (col >> 16) & 255, (col >> 8) & 255, col & 255))) g.FillEllipse(b, r.X + 196, r.Y + 13, 14, 14);
                if (cod == (int)Op.Volumen && vol >= 0)
                {
                    using (var b = new SolidBrush(Color.FromArgb(38, 54, 98))) g.FillRectangle(b, r.X + 42, r.Bottom - 6, 160, 3);
                    using (var b = new SolidBrush(azul)) g.FillRectangle(b, r.X + 42, r.Bottom - 6, 160 * vol / 100f, 3);
                }
                y += AltoFila;
            }

            // Pie: ayuda o mensaje
            string pie = DateTime.Now < mensajeHasta ? mensaje : "↑↓ moverse  ✕ elegir  △ widgets  □ encontrar  ○ cerrar";
            T(g, pie, fS, DateTime.Now < mensajeHasta ? Color.FromArgb(255, 200, 90) : gris, new Rectangle(12, y + 6, 416, 26), true);
        }
    }

    // Perfil, luz, ahorro, widgets, volumen, encontrar, al cargar, apagar, abrir, cerrar
    static readonly string[] IconosFilas = { "\uF1DE", "\uF53F", "\uF06C", "\uF009", "\uF028", "\uF601", "\uF0E7", "\uF011", "\uF08E", "\uF00D" };

    static void T(Graphics g, string s, Font f, Color c, Rectangle r, bool centro, bool derecha = false)
    {
        var fl = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;
        fl |= derecha ? TextFormatFlags.Right : centro ? TextFormatFlags.HorizontalCenter : TextFormatFlags.Left;
        // TextRenderer no respeta el achicado del panel: se escala a mano la letra y el lugar
        float k = g.Transform.Elements[0];
        if (Math.Abs(k - 1) < 0.01f) { TextRenderer.DrawText(g, s, f, r, c, fl); return; }
        var t = g.Transform; float dx = t.Elements[4], dy = t.Elements[5];
        var rr = new Rectangle((int)(r.X * k + dx), (int)(r.Y * k + dy), (int)Math.Ceiling(r.Width * k), (int)Math.Ceiling(r.Height * k));
        g.ResetTransform();
        try { using (var f2 = new Font(f.FontFamily, f.Size * k, f.Style, f.Unit)) TextRenderer.DrawText(g, s, f2, rr, c, fl); }
        finally { g.Transform = t; t.Dispose(); }
    }

    protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); }
}
// ---- Rocket League: lee tus puntos y tu rango de la pantalla de fin de partida ----
// Solo mientras Rocket League está adelante: cada 2 s mira una franja chiquita de abajo al centro.
// Cuando aparece "DIVISIÓN" (la pantalla final de las partidas con rango), lee la tabla con el
// lector de texto de Windows y busca tu fila comparando tu nombre (el de abajo a la izquierda).
static class LectorRL
{
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

    public class Palabra { public float X, Y, W, H; public string T; public float CX { get { return X + W / 2; } } public float CY { get { return Y + H / 2; } } }
    public class Resultado { public int Modo = -1, Rango = -1, Div = -1, Puntos = int.MinValue, Cambio = int.MinValue; }

    static System.Threading.Timer reloj;
    static int ocupado;
    static bool yaLeido;
    static DateTime ultimoRL = DateTime.MinValue, reintento = DateTime.MinValue;
    static System.Diagnostics.Process ps;
    static StreamWriter psIn; static StreamReader psOut;
    static bool sinMotor;
    static DateTime noAbrirHasta = DateTime.MinValue;
    static readonly string Temp = Path.Combine(Path.GetTempPath(), "BateriaDualSense_rl.png");
    public static DateTime UltimaLectura = DateTime.MinValue;

    public static bool Encendido { get { return DatosCartel.Activo("CF_RL") && AppBandeja.LeerInt("RL_Auto", 1) == 1; } }

    static SynchronizationContext ui;
    public static void Iniciar()
    {
        // Una sola vez: la 3.1.5–3.1.8 a veces guardaba una partida de 2v2 como 1v1; se borra ese 1v1 equivocado
        if (AppBandeja.LeerInt("RL_Arreglo320", 0) == 0)
        {
            AppBandeja.GuardarInt("RL_Arreglo320", 1);
            foreach (var k in new[] { "RL_Pts_0", "RL_Cambio_0", "RL_Cuando_0" }) AppBandeja.BorrarValor(k);
            if (AppBandeja.LeerInt("RL_Modo", 1) == 0) AppBandeja.GuardarInt("RL_Modo", 1);
        }
        ui = SynchronizationContext.Current; if (reloj == null) reloj = new System.Threading.Timer(_ => Tick(), null, 4000, 2000); }

    // ---- Diario de lo que hace (para saber por qué no leyó algo) ----
    static readonly string Carpeta = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BateriaDualSense");
    static string ultimoDiario;
    static void Diario(string t)
    {
        try
        {
            if (t == ultimoDiario) return; ultimoDiario = t;
            Directory.CreateDirectory(Carpeta);
            string f = Path.Combine(Carpeta, "rocket league.txt");
            var fi = new FileInfo(f); if (fi.Exists && fi.Length > 150000) File.Delete(f);
            File.AppendAllText(f, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + t + Environment.NewLine);
        }
        catch { }
    }
    static DateTime ultimaFoto = DateTime.MinValue;
    static void GuardarFoto(Bitmap b, string nombre)
    {
        try { Directory.CreateDirectory(Carpeta); b.Save(Path.Combine(Carpeta, nombre), System.Drawing.Imaging.ImageFormat.Png); } catch { }
    }
    static int Brillo(Bitmap b)
    {
        long s = 0; int n = 0;
        for (int y = 0; y < b.Height; y += 4) for (int x = 0; x < b.Width; x += 4) { var c = b.GetPixel(x, y); s += c.R + c.G + c.B; n++; }
        return n == 0 ? 0 : (int)(s / (3 * n));
    }
    static int negras; static bool avisoNegro;
    static void Avisar(string titulo, string texto)
    {
        var u = ui; if (u == null) return;
        u.Post(_ => { try { AvisoFlotante.Mostrar(titulo, texto, 0); } catch { } }, null);
    }
    public static void Detener() { try { if (reloj != null) reloj.Dispose(); } catch { } reloj = null; CerrarOcr(); }

    static void Tick()
    {
        if (Interlocked.Exchange(ref ocupado, 1) == 1) return;
        try
        {
            Rectangle pant;
            if (!Encendido || sinMotor || !RocketAdelante(out pant))
            {
                if (sinMotor) Diario("No hay lector de texto de Windows disponible");
                if (ps != null && (DateTime.Now - ultimoRL).TotalSeconds > 90) CerrarOcr();
                return;
            }
            if ((DateTime.Now - ultimoRL).TotalSeconds > 60) Diario("Rocket League adelante, pantalla " + pant.Width + "x" + pant.Height);
            ultimoRL = DateTime.Now;
            // 1) Franja de abajo al centro: ahí dice "ORO III / DIVISIÓN II" solo al terminar una partida con rango
            var franja = Zona(pant, 0.38, 0.80, 0.64, 0.95);
            List<Palabra> pr;
            using (var b = Capturar(franja))
            {
                // Pantalla completa exclusiva: Windows no deja copiarla y sale negra
                if (Brillo(b) < 3) { if (++negras == 15 && !avisoNegro) { avisoNegro = true; Diario("La captura sale negra (pantalla completa exclusiva)"); Avisar("Rocket League", "Para leer tus puntos, poné el juego en Pantalla completa sin bordes (Opciones → Video)."); } }
                else negras = 0;
                if ((DateTime.Now - ultimaFoto).TotalSeconds > 10) { ultimaFoto = DateTime.Now; GuardarFoto(b, "rl franja.png"); }
                pr = Ocr(b, franja, pant);
            }
            if (pr == null) { Diario("El lector de texto no respondió"); return; }
            int rango, div;
            string leido = string.Join(" ", pr.Select(q => q.T));
            if (!InterpretarRango(pr, out rango, out div)) { if (leido.Length > 0) Diario("Abajo dice: " + leido); yaLeido = false; return; }
            if (yaLeido || DateTime.Now < reintento) return;
            // 2) La tabla de puntos y tu nombre (abajo a la izquierda)
            var tabla = Zona(pant, 0.22, 0.15, 0.86, 0.66);
            var zonaNombre = Zona(pant, 0.02, 0.88, 0.26, 0.97);
            List<Palabra> pt, pn; Bitmap bt = null;
            try
            {
                Diario("Pantalla final: " + leido);
                bt = Capturar(tabla); GuardarFoto(bt, "rl tabla.png"); pt = Ocr(bt, tabla, pant);
                using (var bn = Capturar(zonaNombre)) pn = Ocr(bn, zonaNombre, pant);
                if (pt == null) return;
                var res = Interpretar(pt, pn ?? new List<Palabra>(), rango, div, (x, y) => ColorEn(bt, tabla, pant, x, y));
                if (res == null && pt.Count < 6) { Diario("Todavía no está la tabla de puntos"); reintento = DateTime.Now.AddSeconds(1); return; }
                if (res == null)
                {
                    Diario("No encontré tu fila. Tabla: " + string.Join(" ", pt.Select(q => q.T)) + " | Nombre: " + string.Join(" ", (pn ?? new List<Palabra>()).Select(q => q.T)));
                    reintento = DateTime.Now.AddSeconds(2); return;
                }
                Guardar(res);
                Diario("Leído: modo " + res.Modo + ", " + DatosCartel.RangosRL[res.Rango] + " div " + (res.Div + 1) + ", puntos " + res.Puntos + ", cambio " + res.Cambio);
                yaLeido = true;
            }
            finally { if (bt != null) bt.Dispose(); }
        }
        catch (Exception e) { Diario("Error: " + e.Message); Registro.Error("Leer el rango de Rocket League", e); }
        finally { Interlocked.Exchange(ref ocupado, 0); }
    }

    static bool RocketAdelante(out Rectangle pant)
    {
        pant = Rectangle.Empty;
        IntPtr h = GetForegroundWindow(); if (h == IntPtr.Zero) return false;
        uint pid; GetWindowThreadProcessId(h, out pid);
        try
        {
            using (var p = System.Diagnostics.Process.GetProcessById((int)pid))
                if (!p.ProcessName.StartsWith("RocketLeague", StringComparison.OrdinalIgnoreCase)) return false;
        }
        catch { return false; }
        pant = System.Windows.Forms.Screen.FromHandle(h).Bounds;
        return pant.Width > 0;
    }

    static Rectangle Zona(Rectangle p, double x1, double y1, double x2, double y2)
    { return Rectangle.FromLTRB(p.X + (int)(p.Width * x1), p.Y + (int)(p.Height * y1), p.X + (int)(p.Width * x2), p.Y + (int)(p.Height * y2)); }

    static Bitmap Capturar(Rectangle z)
    {
        var b = new Bitmap(z.Width, z.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(b)) g.CopyFromScreen(z.Location, Point.Empty, z.Size);
        return b;
    }

    static Color ColorEn(Bitmap b, Rectangle z, Rectangle pant, float fx, float fy)
    {
        int x = (int)(pant.X + fx * pant.Width) - z.X, y = (int)(pant.Y + fy * pant.Height) - z.Y;
        if (x < 0 || y < 0 || x >= b.Width || y >= b.Height) return Color.Black;
        return b.GetPixel(x, y);
    }

    // ---- Lector de texto de Windows (un PowerShell escondido que queda abierto mientras jugás) ----
    const string ScriptOcr = @"
[Console]::OutputEncoding = [Text.Encoding]::UTF8
try {
Add-Type -AssemblyName System.Runtime.WindowsRuntime
$null = [Windows.Storage.StorageFile, Windows.Storage, ContentType=WindowsRuntime]
$null = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType=WindowsRuntime]
$null = [Windows.Graphics.Imaging.BitmapDecoder, Windows.Graphics, ContentType=WindowsRuntime]
try { $null = [Windows.Globalization.Language, Windows.Globalization, ContentType=WindowsRuntime] } catch {}
$at = ([System.WindowsRuntimeSystemExtensions].GetMethods() | ? { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]
function Await($t, $tipo) { $n = $at.MakeGenericMethod($tipo).Invoke($null, @($t)); $n.Wait(-1) | Out-Null; $n.Result }
$eng = $null
foreach ($l in 'es-ES','es-MX','es-419','en-US') { try { $lang = New-Object Windows.Globalization.Language $l; if ([Windows.Media.Ocr.OcrEngine]::IsLanguageSupported($lang)) { $eng = [Windows.Media.Ocr.OcrEngine]::TryCreateFromLanguage($lang); if ($eng -ne $null) { break } } } catch {} }
if ($eng -eq $null) { $eng = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages() }
if ($eng -eq $null) { 'SINMOTOR'; exit }
'LISTO ' + $eng.RecognizerLanguage.LanguageTag
while ($true) {
  $ruta = [Console]::In.ReadLine()
  if ($ruta -eq $null -or $ruta -eq 'SALIR') { break }
  try {
    $f = Await ([Windows.Storage.StorageFile]::GetFileFromPathAsync($ruta)) ([Windows.Storage.StorageFile])
    $s = Await ($f.OpenAsync([Windows.Storage.FileAccessMode]::Read)) ([Windows.Storage.Streams.IRandomAccessStream])
    $d = Await ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($s)) ([Windows.Graphics.Imaging.BitmapDecoder])
    $b = Await ($d.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])
    $r = Await ($eng.RecognizeAsync($b)) ([Windows.Media.Ocr.OcrResult])
    foreach ($ln in $r.Lines) { foreach ($w in $ln.Words) { $q = $w.BoundingRect; 'P|' + [int]$q.X + '|' + [int]$q.Y + '|' + [int]$q.Width + '|' + [int]$q.Height + '|' + $w.Text } }
    $b.Dispose(); $s.Dispose()
  } catch { 'ERR|' + $_ }
  'FIN'
}
} catch { 'ERROR ' + $_ }
";

    static bool AbrirOcr()
    {
        if (ps != null && !ps.HasExited) return true;
        CerrarOcr();
        if (DateTime.Now < noAbrirHasta) return false;
        noAbrirHasta = DateTime.Now.AddMinutes(3);   // si falla, no reintenta enseguida
        string cod = Convert.ToBase64String(Encoding.Unicode.GetBytes(ScriptOcr));
        var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + cod)
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
        };
        ps = System.Diagnostics.Process.Start(psi);
        ps.ErrorDataReceived += (s, e) => { };
        ps.BeginErrorReadLine();
        psIn = ps.StandardInput; psIn.AutoFlush = true; psOut = ps.StandardOutput;
        string primera = LeerLinea(20000);
        if (primera == null || !primera.StartsWith("LISTO"))
        {
            if (primera != null && primera.StartsWith("SINMOTOR")) sinMotor = true;
            Registro.Error("Lector de texto de Windows", new Exception(primera ?? "no respondió"));
            CerrarOcr(); return false;
        }
        noAbrirHasta = DateTime.MinValue;
        Diario("Lector de texto listo (" + primera.Trim() + ")");
        return true;
    }

    static string LeerLinea(int ms)
    {
        var t = psOut.ReadLineAsync();
        return t.Wait(ms) ? t.Result : null;
    }

    static void CerrarOcr()
    {
        var p = ps; ps = null;
        if (p == null) return;
        try { if (!p.HasExited) { try { psIn.WriteLine("SALIR"); } catch { } if (!p.WaitForExit(800)) p.Kill(); } } catch { }
        try { p.Dispose(); } catch { }
    }

    // Agranda la imagen al doble (lee mejor la letra chica) y devuelve las palabras con su lugar en la pantalla (0 a 1)
    static List<Palabra> Ocr(Bitmap b, Rectangle z, Rectangle pant)
    {
        if (!AbrirOcr()) return null;
        using (var g2 = new Bitmap(b.Width * 2, b.Height * 2))
        {
            using (var g = Graphics.FromImage(g2)) { g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.DrawImage(b, 0, 0, g2.Width, g2.Height); }
            using (var gris = Preparar(g2)) gris.Save(Temp, System.Drawing.Imaging.ImageFormat.Png);
        }
        psIn.WriteLine(Temp);
        var l = new List<Palabra>();
        while (true)
        {
            string s = LeerLinea(15000);
            if (s == null) { CerrarOcr(); return null; }
            if (s == "FIN") break;
            if (!s.StartsWith("P|")) continue;
            var p = s.Split('|');
            if (p.Length < 6) continue;
            float x = float.Parse(p[1]) / 2, y = float.Parse(p[2]) / 2, w = float.Parse(p[3]) / 2, h = float.Parse(p[4]) / 2;
            l.Add(new Palabra { X = (z.X - pant.X + x) / pant.Width, Y = (z.Y - pant.Y + y) / pant.Height, W = w / pant.Width, H = h / pant.Height, T = string.Join("|", p, 5, p.Length - 5) });
        }
        return l;
    }

    // Letras claras sobre fondo oscuro de color → letras negras sobre blanco (el lector lee mucho mejor)
    public static Bitmap Preparar(Bitmap b)
    {
        var r = new Bitmap(b.Width, b.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        var rect = new Rectangle(0, 0, b.Width, b.Height);
        var db = b.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        var dr = r.LockBits(rect, System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        var px = new byte[db.Stride * b.Height];
        Marshal.Copy(db.Scan0, px, 0, px.Length);
        for (int y = 0; y < b.Height; y++)
            for (int x = 0; x < b.Width; x++)
            {
                int i = y * db.Stride + x * 3;
                int mx = Math.Max(px[i], Math.Max(px[i + 1], px[i + 2])), mn = Math.Min(px[i], Math.Min(px[i + 1], px[i + 2]));
                // brillo alto y poco color = letra blanca; letra de color (verde/rojo/naranja) también cuenta
                int v = mx - (mx - mn) / 4;
                v = v < 110 ? 255 : v > 190 ? 0 : 255 - (v - 110) * 255 / 80;
                px[i] = px[i + 1] = px[i + 2] = (byte)v;
            }
        Marshal.Copy(px, 0, dr.Scan0, px.Length);
        b.UnlockBits(db); r.UnlockBits(dr);
        return r;
    }

    // ---- Entender lo que se leyó ----
    public static string Normal(string s)
    {
        var sb = new StringBuilder();
        foreach (char c0 in s.ToUpperInvariant())
        {
            char c = c0;
            if ("ÁÀÄÂ".IndexOf(c) >= 0) c = 'A'; else if ("ÉÈËÊ".IndexOf(c) >= 0) c = 'E'; else if ("ÍÌÏÎ".IndexOf(c) >= 0) c = 'I';
            else if ("ÓÒÖÔØ".IndexOf(c) >= 0) c = 'O'; else if ("ÚÙÜÛ".IndexOf(c) >= 0) c = 'U';
            sb.Append(c);
        }
        return sb.ToString();
    }

    static int Romano(string t)
    {
        var s = new StringBuilder();
        foreach (char c in t.ToUpperInvariant()) { if ("IL1|!".IndexOf(c) >= 0) s.Append('I'); else if (c == 'V') s.Append('V'); else if (char.IsLetterOrDigit(c)) return 0; }
        switch (s.ToString()) { case "I": return 1; case "II": return 2; case "III": return 3; case "IV": return 4; }
        return 0;
    }

    static List<List<Palabra>> Lineas(List<Palabra> l, float tol)
    {
        var res = new List<List<Palabra>>();
        foreach (var p in l.OrderBy(q => q.CY))
        {
            var ult = res.Count > 0 ? res[res.Count - 1] : null;
            if (ult != null && Math.Abs(ult.Average(q => q.CY) - p.CY) < tol) ult.Add(p); else res.Add(new List<Palabra> { p });
        }
        foreach (var r in res) r.Sort((a, b) => a.X.CompareTo(b.X));
        return res;
    }

    static readonly string[][] Niveles = {
        new[] { "BRONCE", "BRONZE" }, new[] { "PLATA", "SILVER" }, new[] { "ORO", "GOLD" }, new[] { "PLATINO", "PLATINUM" },
        new[] { "DIAMANTE", "DIAMOND" }, new[] { "CAMPEON", "CHAMPION" } };

    // "ORO III" + "DIVISIÓN II" → rango 9 (Oro III), división 1 (II)
    public static bool InterpretarRango(List<Palabra> pr, out int rango, out int div)
    {
        rango = -1; div = -1;
        var t = pr.Select(p => Normal(p.T).Replace('0', 'O').Trim('.', ',', ':', '-')).ToList();
        for (int i = 0; i < t.Count; i++)
        {
            if (t[i] == "SUPERSONIC" || t[i] == "LEYENDA") { rango = DatosCartel.RangosRL.Length - 1; div = 0; return true; }
            bool gran = t[i] == "GRAN" || t[i] == "GRAND";
            int k = gran ? i + 1 : i;
            if (k >= t.Count) continue;
            if (!gran && i > 0 && (t[i - 1] == "GRAN" || t[i - 1] == "GRAND")) continue;   // ya se leyó como Gran Campeón
            for (int n = 0; n < Niveles.Length; n++)
                if (Array.IndexOf(Niveles[n], t[k]) >= 0 && k + 1 < t.Count)
                {
                    int num = Romano(t[k + 1]);
                    if (num < 1 || num > 3) continue;
                    if (n == 5 && gran) rango = 19 + num - 1; else rango = 1 + n * 3 + num - 1;
                }
            // "DIVISIÓN" a veces se lee mal ("OIVISICN", "CI\"ISICN"): alcanza con que se parezca
            if (i + 1 < t.Count && (t[i].StartsWith("DIVISI") || (t[i].Length >= 6 && Similitud(t[i], "DIVISION") >= 50)))
            { int d = Romano(t[i + 1]); if (d >= 1) div = d - 1; }
        }
        return rango > 0;   // la división puede no leerse: se usa la que ya estaba
    }

    static int Similitud(string a, string b)   // 0 a 100
    {
        a = Limpio(a); b = Limpio(b);
        if (a.Length == 0 || b.Length == 0) return 0;
        var d = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (int j = 0; j <= b.Length; j++) d[0, j] = j;
        for (int i = 1; i <= a.Length; i++)
            for (int j = 1; j <= b.Length; j++)
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return 100 - 100 * d[a.Length, b.Length] / Math.Max(a.Length, b.Length);
    }

    static string Limpio(string s)
    {
        var sb = new StringBuilder();
        foreach (char c in Normal(s)) { char x = c == '0' ? 'O' : c == '1' || c == '|' || c == 'L' ? 'I' : c; if (char.IsLetterOrDigit(x)) sb.Append(x); }
        return sb.ToString();
    }

    static bool EsPuntos(string s, out int v)
    {
        // "611" o "611i." (el ícono de al lado a veces se lee como letras)
        v = 0; int n = 0;
        while (n < s.Length && char.IsDigit(s[n])) n++;
        // lo de después ("i.", ".1-", "ai-") es el ícono de al lado leído como letras
        if (n < 3 || n > 4 || s.Length - n > 4) return false;
        if (n < s.Length && char.IsDigit(s[n])) return false;
        v = int.Parse(s.Substring(0, n)); return true;
    }

    static bool EsCambio(string s, out int v, out bool conSigno)
    {
        v = 0; conSigno = false; s = s.Trim();
        int signo = 1;
        if (s.Length > 0 && "+-−–—".IndexOf(s[0]) >= 0) { conSigno = true; signo = s[0] == '+' ? 1 : -1; s = s.Substring(1); }
        if (s.Length < 1 || s.Length > 3) return false;
        foreach (char c in s) if (!char.IsDigit(c)) return false;
        v = signo * int.Parse(s); return true;
    }

    // La tabla: cada fila tiene "cambio  puntos  [ícono] nombre". Tu fila es la que coincide con tu nombre.
    public static Resultado Interpretar(List<Palabra> tabla, List<Palabra> zonaNombre, int rango, int div, Func<float, float, Color> color)
    {
        var filas = new List<Tuple<float, int, Palabra, Palabra>>();   // alto, puntos, palabra de puntos, palabra de cambio
        foreach (var p in tabla)
        {
            int v; if (p.CX > 0.375f || !EsPuntos(p.T, out v)) continue;
            if (filas.Any(f => Math.Abs(f.Item1 - p.CY) < 0.012f)) continue;
            // el cambio está a la izquierda, en la misma fila
            Palabra cam = tabla.Where(q => q != p && q.CX < p.X && Math.Abs(q.CY - p.CY) < 0.012f).OrderByDescending(q => q.X).FirstOrDefault();
            filas.Add(Tuple.Create(p.CY, v, p, cam));
        }
        if (filas.Count == 0) return null;

        // Tu nombre: lo que dice abajo a la izquierda (o el que ya aprendimos)
        var nombres = Lineas(zonaNombre, 0.01f).Select(l => string.Join(" ", l.Select(q => q.T))).Where(s => Limpio(s).Length >= 3).ToList();
        string aprendido = AppBandeja.LeerTexto("RL_Nombre", "");
        if (aprendido.Length > 0) nombres.Add(aprendido);
        if (nombres.Count == 0) return null;

        int mejor = -1, mejorSim = 0; string mejorNombre = null;
        for (int i = 0; i < filas.Count; i++)
        {
            float y = filas[i].Item1;
            // el nombre va un poco más arriba que los puntos; abajo está el título (ej. "TODA UNA ESTRELLA")
            var pal = tabla.Where(q => q.CX > 0.40f && q.CX < 0.62f && q.CY > y - 0.024f && q.CY < y + 0.003f).OrderBy(q => q.X).ToList();
            string fila = string.Join(" ", pal.Select(q => q.T));
            foreach (var n in nombres)
            {
                int s = Math.Max(Similitud(fila, n), pal.Count > 1 ? Similitud(pal[pal.Count - 1].T, n) : 0);
                if (s > mejorSim) { mejorSim = s; mejor = i; mejorNombre = fila; }
            }
        }
        if (mejor < 0 || mejorSim < 60) return null;

        var res = new Resultado { Rango = rango, Div = div, Puntos = filas[mejor].Item2 };
        res.Modo = Modo(tabla);
        var c = filas[mejor].Item4;
        int cv; bool signo;
        if (c != null && EsCambio(c.T, out cv, out signo))
        {
            if (!signo)
            {
                // sin signo: el color dice si subió (verde) o bajó (rojo)
                int rr = 0, gg = 0, k = 0;
                for (float fx = c.X; fx < c.X + c.W; fx += c.W / 6) { var col = color(fx, c.CY); if (col.R + col.G > 200) { rr += col.R; gg += col.G; k++; } }
                if (k > 0 && rr > gg + 40 * k) cv = -Math.Abs(cv);
            }
            res.Cambio = cv;
        }
        if (mejorSim >= 75 && mejorNombre != null) AppBandeja.GuardarTexto("RL_Nombre", mejorNombre);
        return res;
    }

    // El modo sale de contar jugadores por equipo en la columna "PUNTAJE" (cada equipo tiene su encabezado).
    // Los puntos de los que se fueron se leen mal (están apagados), por eso no se cuentan esos.
    public static int Modo(List<Palabra> tabla)
    {
        var enc = tabla.Where(q => Normal(q.T).StartsWith("PUNTAJ") || Normal(q.T) == "SCORE").OrderBy(q => q.CY).ToList();
        if (enc.Count == 0) return -1;
        int maximo = 0;
        for (int i = 0; i < enc.Count; i++)
        {
            float desde = enc[i].CY + 0.01f, hasta = i + 1 < enc.Count ? enc[i + 1].CY - 0.01f : enc[i].CY + 0.2f;
            var filas = new List<float>();
            foreach (var q in tabla)
            {
                if (q.CY <= desde || q.CY >= hasta || Math.Abs(q.CX - enc[i].CX) > 0.035f) continue;
                string t = q.T.Trim('.', ',', '@', '|');
                if (t.Length == 0 || t.Length > 4 || !t.All(char.IsDigit)) continue;
                if (!filas.Any(y => Math.Abs(y - q.CY) < 0.015f)) filas.Add(q.CY);
            }
            maximo = Math.Max(maximo, filas.Count);
        }
        return maximo >= 1 && maximo <= 3 ? maximo - 1 : -1;
    }

    static void Guardar(Resultado r)
    {
        // El modo solo cambia si se ven 2 o más jugadores en un equipo: con 1 por equipo puede ser 1v1
        // o un 2v2 donde se fueron jugadores (sus filas apagadas no se leen). En la duda, queda el que estaba.
        int m = r.Modo >= 1 ? r.Modo : DatosCartel.ModoRL;
        AppBandeja.GuardarInt("RL_Modo", m);
        AppBandeja.GuardarInt("RL_Rango_" + m, r.Rango);
        int div = r.Div;
        if (div < 0) div = DatosCartel.RangoRL(m) == r.Rango ? DatosCartel.DivRL(m) : 0;   // no se leyó: queda la que estaba
        r.Div = div;
        AppBandeja.GuardarInt("RL_Div_" + m, div);
        // Si no se pudo leer el +/−, sale de la diferencia con la última partida (si fue hace poco)
        if (r.Cambio == int.MinValue)
        {
            int antes = DatosCartel.PuntosRL(m);
            long cuando = AppBandeja.LeerInt("RL_Cuando_" + m, 0);
            long ahora = (long)(DateTime.Now - new DateTime(2026, 1, 1)).TotalMinutes;
            r.Cambio = antes != int.MinValue && ahora - cuando < 180 && Math.Abs(r.Puntos - antes) <= 40 ? r.Puntos - antes : 0;
        }
        AppBandeja.GuardarInt("RL_Cuando_" + m, (int)(DateTime.Now - new DateTime(2026, 1, 1)).TotalMinutes);
        AppBandeja.GuardarInt("RL_Pts_" + m, r.Puntos);
        AppBandeja.GuardarInt("RL_Cambio_" + m, r.Cambio);
        DatosCartel.Aprender(m, r.Rango, r.Div, r.Puntos);
        UltimaLectura = DateTime.Now;
    }
}
// ---- Lectura del control por HID (sin drivers ni programas extra) ----
static class DualSense
{
    const ushort VID_SONY = 0x054C;
    static readonly ushort[] PIDS = { 0x0CE6 /* DualSense */, 0x0DF2 /* DualSense Edge */ };

    [StructLayout(LayoutKind.Sequential)]
    struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid Clase; public int Flags; public IntPtr Reservado; }

    [StructLayout(LayoutKind.Sequential)]
    struct HIDD_ATTRIBUTES { public int Size; public ushort VendorID; public ushort ProductID; public ushort Version; }

    [StructLayout(LayoutKind.Sequential)]
    struct HIDP_CAPS
    {
        public ushort Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes, NumberInputButtonCaps, NumberInputValueCaps, NumberInputDataIndices,
            NumberOutputButtonCaps, NumberOutputValueCaps, NumberOutputDataIndices,
            NumberFeatureButtonCaps, NumberFeatureValueCaps, NumberFeatureDataIndices;
    }

    [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid g);
    [DllImport("hid.dll")] static extern bool HidD_GetAttributes(SafeFileHandle h, ref HIDD_ATTRIBUTES a);
    [DllImport("hid.dll")] static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr p);
    [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(IntPtr p);
    [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr p, ref HIDP_CAPS c);
    [DllImport("hid.dll")] static extern bool HidD_GetFeature(SafeFileHandle h, byte[] b, int len);

    [DllImport("setupapi.dll", SetLastError = true)]
    static extern IntPtr SetupDiGetClassDevs(ref Guid g, IntPtr e, IntPtr w, int flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr di, ref Guid g, int idx, ref SP_DEVICE_INTERFACE_DATA d);
    [DllImport("setupapi.dll", SetLastError = true, EntryPoint = "SetupDiGetDeviceInterfaceDetailW")]
    static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SP_DEVICE_INTERFACE_DATA d, IntPtr det, int size, out int req, IntPtr di);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFile(string n, uint acc, uint share, IntPtr sa, uint disp, uint flags, IntPtr t);

    const int DIGCF_PRESENT = 0x2, DIGCF_DEVICEINTERFACE = 0x10;
    const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000, SHARE_RW = 3, OPEN_EXISTING = 3, OVERLAPPED = 0x40000000;

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool WriteFile(SafeFileHandle h, byte[] buf, int len, out int escritos, IntPtr ov);

    // Lee todos los DualSense conectados (uno o varios)
    public static List<EstadoControl> LeerTodos()
    {
        var lista = new List<EstadoControl>();
        foreach (var ruta in Rutas())
        {
            EstadoControl est = null;
            try { est = LeerDe(ruta); } catch (Exception ex) { Registro.Error("Leer " + ruta, ex); }
            if (est == null) continue;
            // El mismo control enchufado por cable y Bluetooth a la vez: quedarse con el cable
            var ya = lista.Find(x => x.Clave == est.Clave);
            if (ya != null) { if (ya.Bluetooth && !est.Bluetooth) lista[lista.IndexOf(ya)] = est; continue; }
            lista.Add(est);
        }
        return lista;
    }

    static System.Collections.Generic.List<string> Rutas()
    {
        var lista = new System.Collections.Generic.List<string>();
        Guid g; HidD_GetHidGuid(out g);
        IntPtr set = SetupDiGetClassDevs(ref g, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return lista;
        try
        {
            for (int i = 0; ; i++)
            {
                var d = new SP_DEVICE_INTERFACE_DATA(); d.cbSize = Marshal.SizeOf(d);
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref g, i, ref d)) break;
                int req;
                SetupDiGetDeviceInterfaceDetail(set, ref d, IntPtr.Zero, 0, out req, IntPtr.Zero);
                if (req <= 0) continue;
                IntPtr buf = Marshal.AllocHGlobal(req);
                try
                {
                    Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                    if (SetupDiGetDeviceInterfaceDetail(set, ref d, buf, req, out req, IntPtr.Zero))
                    {
                        string ruta = Marshal.PtrToStringUni(new IntPtr(buf.ToInt64() + 4));
                        string low = ruta.ToLowerInvariant();
                        if (low.Contains("054c")) lista.Add(ruta); // solo dispositivos Sony
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return lista;
    }

    class Info { public bool Edge, Bluetooth; public int Entrada, Salida, Feature; public string Clave; }
    static readonly Dictionary<string, Info> infos = new Dictionary<string, Info>();

    // Datos fijos de cada control (se averiguan una sola vez)
    static Info ObtenerInfo(string ruta)
    {
        Info inf;
        lock (infos) if (infos.TryGetValue(ruta, out inf)) return inf;
        using (var h0 = CreateFile(ruta, 0, SHARE_RW, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
        {
            if (h0.IsInvalid) return null;
            var a = new HIDD_ATTRIBUTES(); a.Size = Marshal.SizeOf(a);
            if (!HidD_GetAttributes(h0, ref a) || a.VendorID != VID_SONY || Array.IndexOf(PIDS, a.ProductID) < 0) return null;
            inf = new Info { Edge = a.ProductID == 0x0DF2 };
            IntPtr pre;
            if (!HidD_GetPreparsedData(h0, out pre)) return null;
            try
            {
                var caps = new HIDP_CAPS();
                HidP_GetCaps(pre, ref caps);
                inf.Entrada = caps.InputReportByteLength; inf.Salida = caps.OutputReportByteLength; inf.Feature = caps.FeatureReportByteLength;
            }
            finally { HidD_FreePreparsedData(pre); }
        }
        if (inf.Entrada < 64) return null;
        inf.Bluetooth = inf.Entrada > 64;
        // Pedir la dirección del control con un límite de 2 s (si el control no responde, se usa otra forma de identificarlo)
        var tm = Task.Factory.StartNew(() => LeerMac(ruta, inf));
        string mac = tm.Wait(2000) ? tm.Result : null;
        inf.Clave = mac ?? ruta;
        lock (infos) infos[ruta] = inf;
        return inf;
    }

    // Dirección única del control (sirve para reconocerlo aunque cambie de cable a Bluetooth)
    static string LeerMac(string ruta, Info inf)
    {
        try
        {
            using (var h = CreateFile(ruta, GENERIC_READ | GENERIC_WRITE, SHARE_RW, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
            {
                if (h.IsInvalid) return null;
                var f = new byte[Math.Max(inf.Feature, 64)];
                f[0] = 0x09;
                if (!HidD_GetFeature(h, f, f.Length)) return null;
                var sb = new StringBuilder();
                for (int i = 6; i >= 1; i--) sb.Append(f[i].ToString("X2"));
                string mac = sb.ToString();
                if (mac == "000000000000") return null;
                return mac;
            }
        }
        catch { return null; }
    }

    static EstadoControl LeerDe(string ruta)
    {
        var inf = ObtenerInfo(ruta);
        if (inf == null) return null;
        int largoEntrada = inf.Entrada, largoFeature = inf.Feature;
        bool bluetooth = inf.Bluetooth;

        var h = CreateFile(ruta, GENERIC_READ | GENERIC_WRITE, SHARE_RW, IntPtr.Zero, OPEN_EXISTING, OVERLAPPED, IntPtr.Zero);
        if (h.IsInvalid) { h.Dispose(); return null; }

        using (var fs = new FileStream(h, FileAccess.ReadWrite, largoEntrada, true))
        {
            bool pedidoExtendido = false;
            var conteo = new int[16]; int validas = 0, ultimoEstado = 0;
            byte[] entrada = null;
            for (int intento = 0; intento < 24 && validas < 8; intento++)
            {
                var buf = new byte[largoEntrada];
                var t = fs.ReadAsync(buf, 0, largoEntrada);
                try { if (!t.Wait(1500)) return null; } catch { return null; }
                if (t.Result <= 0) return null;

                int pos = -1;
                if (!bluetooth && buf[0] == 0x01) pos = 53;      // cable USB
                else if (bluetooth && buf[0] == 0x31) pos = 54;  // Bluetooth (modo completo)
                else if (bluetooth && buf[0] == 0x01 && !pedidoExtendido)
                {
                    // Por Bluetooth el control arranca en modo básico (sin batería).
                    // Pedir la calibración lo pasa al modo completo.
                    pedidoExtendido = true;
                    var f = new byte[Math.Max(largoFeature, 64)];
                    f[0] = 0x05;
                    try { HidD_GetFeature(fs.SafeFileHandle, f, f.Length); } catch { }
                    continue;
                }
                if (pos < 0 || pos >= t.Result) continue;
                // Juntar varias lecturas y quedarse con la que más se repite (descarta saltos sueltos)
                byte b = buf[pos];
                conteo[b & 0x0F]++; ultimoEstado = b >> 4; validas++;
                if (entrada == null)
                {
                    int o = buf[0] == 0x31 ? 2 : 1;
                    entrada = new[] { buf[o], buf[o + 1], buf[o + 2], buf[o + 3], buf[o + 4], buf[o + 5], buf[o + 7], buf[o + 8], buf[o + 9] };
                }
            }
            if (validas == 0) return null;
            int nivel = 0;
            for (int i = 1; i < 16; i++) if (conteo[i] > conteo[nivel]) nivel = i;
            var e = new EstadoControl
            {
                Conectado = true,
                Bluetooth = bluetooth,
                Edge = inf.Edge,
                Ruta = ruta,
                Clave = inf.Clave,
                Puerto = bluetooth ? null : PuertoUSB.Detectar(ruta),
                // Al enchufarlo, a veces el control manda "carga completa" un instante aunque no esté lleno:
                // solo se cree si además informa 90% o más; si no, se toma como "cargando"
                Cargando = ultimoEstado == 0x1 || (ultimoEstado == 0x2 && nivel < 9),
                Lleno = ultimoEstado == 0x2 && nivel >= 9,
                Entrada = entrada
            };
            e.Porcentaje = e.Lleno ? 100 : Math.Max(5, Math.Min(100, nivel * 10));
            return e;
        }
    }

    // ---- Color de la luz ----
    static byte secuencia;
    static readonly uint[] tablaCrc = CrearTablaCrc();
    static uint[] CrearTablaCrc()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++) { uint c = i; for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1; t[i] = c; }
        return t;
    }
    static uint Crc(byte[] datos, int largo, byte semilla)
    {
        uint c = 0xFFFFFFFF;
        c = tablaCrc[(c ^ semilla) & 0xFF] ^ (c >> 8);
        for (int i = 0; i < largo; i++) c = tablaCrc[(c ^ datos[i]) & 0xFF] ^ (c >> 8);
        return ~c;
    }

    // rgb = -1 devuelve la luz original del control. ahorro = luz tenue y sin luces de jugador
    public static bool EnviarColor(string ruta, int rgb) { return EnviarLuz(ruta, rgb, false); }

    // leds: lucecitas de jugador a mostrar (bits 0-4, de izquierda a derecha); -1 = no tocarlas
    public static bool EnviarLuz(string ruta, int rgb, bool ahorro, int leds = -1)
    {
        if (rgb < 0 && !ahorro && leds >= 0)
        {
            // Volver a la luz original y después dibujar la batería en las lucecitas
            EnviarLuz(ruta, -1, false);
            return Enviar(ruta, (buf, c) => { buf[c + 1] = 0x10; buf[c + 43] = (byte)leds; });
        }
        return Enviar(ruta, (buf, c) =>
        {
            if (rgb < 0 && ahorro) rgb = 0x0000FF;   // en ahorro, el azul original pero tenue
            if (rgb >= 0)
            {
                int r = (rgb >> 16) & 0xFF, gg = (rgb >> 8) & 0xFF, b = rgb & 0xFF;
                if (ahorro) { r = r * 15 / 100; gg = gg * 15 / 100; b = b * 15 / 100; }
                buf[c + 1] |= 0x04;              // controlar la barra de luz
                buf[c + 38] |= 0x02;             // permitir cambiar el encendido de la luz
                buf[c + 41] = 0x02;              // apagar la luz azul de arranque
                buf[c + 44] = (byte)r; buf[c + 45] = (byte)gg; buf[c + 46] = (byte)b;
            }
            else buf[c + 1] = 0x08;              // devolver la luz al control

            if (leds >= 0)
            {
                buf[c + 1] |= 0x10;              // lucecitas de jugador = batería
                buf[c + 43] = (byte)leds;
            }
            if (ahorro)
            {
                if (leds < 0) { buf[c + 1] |= 0x10; buf[c + 43] = 0x00; }   // apagar las lucecitas de jugador
                buf[c + 38] |= 0x01;             // controlar el brillo
                buf[c + 42] = 0x02;              // brillo bajo
            }
            else if (rgb >= 0)
            {
                buf[c + 38] |= 0x01;
                buf[c + 42] = 0x00;              // brillo normal
            }
        });
    }

    // Vibración: fuerza 0-255 en cada motor
    public static bool Vibrar(string ruta, int izquierdo, int derecho)
    {
        return Enviar(ruta, (buf, c) =>
        {
            buf[c] = 0x01 | 0x02;                // vibración compatible
            buf[c + 2] = (byte)derecho;
            buf[c + 3] = (byte)izquierdo;
        });
    }

    public static void VibrarUnRato(string ruta, int fuerza, int ms)
    {
        new Thread(() => { try { Vibrar(ruta, fuerza, fuerza); Thread.Sleep(ms); Vibrar(ruta, 0, 0); } catch { } }) { IsBackground = true }.Start();
    }

    // Gatillos con resistencia (para probar los gatillos adaptativos)
    public static bool Gatillos(string ruta, bool resistencia)
    {
        return Enviar(ruta, (buf, c) =>
        {
            buf[c] = 0x04 | 0x08;                // efecto en R2 y L2
            if (resistencia)
            {
                buf[c + 10] = 0x01; buf[c + 11] = 0x30; buf[c + 12] = 0xFF;   // R2: resistencia firme desde 1/5 del recorrido
                buf[c + 21] = 0x01; buf[c + 22] = 0x30; buf[c + 23] = 0xFF;   // L2
            }
            else { buf[c + 10] = 0x05; buf[c + 21] = 0x05; }                  // sin resistencia
        });
    }

    // Efecto de gatillos por juego: 0 ninguno, 1 suave, 2 firme, 3 tipo arma (resistencia en un tramo)
    public static bool EfectoGatillos(string ruta, int tipo)
    {
        return Enviar(ruta, (buf, c) =>
        {
            buf[c] = 0x04 | 0x08;
            foreach (int o in new[] { c + 10, c + 21 })   // R2 y L2
            {
                if (tipo == 1) { buf[o] = 0x01; buf[o + 1] = 0x40; buf[o + 2] = 0x60; }
                else if (tipo == 2) { buf[o] = 0x01; buf[o + 1] = 0x20; buf[o + 2] = 0xFF; }
                else if (tipo == 3) { buf[o] = 0x02; buf[o + 1] = 0x60; buf[o + 2] = 0x95; }
                else buf[o] = 0x05;
            }
        });
    }

    // Luz naranja del botón de silencio
    public static bool LuzMicrofono(string ruta, bool encendida)
    {
        return Enviar(ruta, (buf, c) => { buf[c + 1] |= 0x01; buf[c + 8] = (byte)(encendida ? 1 : 0); });
    }

    static readonly object bloqueoSalida = new object();
    static bool Enviar(string ruta, Action<byte[], int> llenar)
    {
        var inf = ObtenerInfo(ruta);
        if (inf == null) return false;
        lock (bloqueoSalida)
        {
            int largo = inf.Bluetooth ? 78 : Math.Max(48, inf.Salida);
            var buf = new byte[largo];
            int c;
            if (inf.Bluetooth) { buf[0] = 0x31; buf[1] = (byte)(secuencia << 4); buf[2] = 0x10; c = 3; secuencia = (byte)((secuencia + 1) & 0x0F); }
            else { buf[0] = 0x02; c = 1; }
            llenar(buf, c);
            if (inf.Bluetooth)
            {
                uint crc = Crc(buf, 74, 0xA2);
                buf[74] = (byte)crc; buf[75] = (byte)(crc >> 8); buf[76] = (byte)(crc >> 16); buf[77] = (byte)(crc >> 24);
            }
            using (var h = CreateFile(ruta, GENERIC_READ | GENERIC_WRITE, SHARE_RW, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
            {
                if (h.IsInvalid) return false;
                int esc;
                return WriteFile(h, buf, buf.Length, out esc, IntPtr.Zero);
            }
        }
    }

    // ---- Apagar el control (solo Bluetooth): Windows corta la conexión y el control se apaga ----
    [StructLayout(LayoutKind.Sequential)] struct BUSCAR_RADIO { public int dwSize; }
    [DllImport("bthprops.cpl", SetLastError = true)] static extern IntPtr BluetoothFindFirstRadio(ref BUSCAR_RADIO p, out IntPtr radio);
    [DllImport("bthprops.cpl", SetLastError = true)] static extern bool BluetoothFindNextRadio(IntPtr busq, out IntPtr radio);
    [DllImport("bthprops.cpl")] static extern bool BluetoothFindRadioClose(IntPtr busq);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(IntPtr h, uint code, ref ulong inB, int inLen, IntPtr outB, int outLen, out int ret, IntPtr ov);

    public static bool Apagar(string clave)
    {
        ulong dir;
        try { dir = Convert.ToUInt64(clave, 16); } catch { return false; }
        bool ok = false;
        var p = new BUSCAR_RADIO { dwSize = 4 };
        IntPtr radio;
        IntPtr busq = BluetoothFindFirstRadio(ref p, out radio);
        if (busq == IntPtr.Zero) return false;
        try
        {
            do
            {
                int ret;
                if (DeviceIoControl(radio, 0x41000C, ref dir, 8, IntPtr.Zero, 0, out ret, IntPtr.Zero)) ok = true;
                CloseHandle(radio);
            } while (!ok && BluetoothFindNextRadio(busq, out radio));
        }
        finally { BluetoothFindRadioClose(busq); }
        return ok;
    }

    // ---- Lectura en vivo para la prueba del control ----
    public class EnVivo
    {
        public volatile bool Activo;
        public volatile int LX = 128, LY = 128, RX = 128, RY = 128, L2, R2, B0 = 8, B1, B2;
        public volatile bool Recibiendo;
        public volatile float IntervaloMs, VariacionMs;   // tiempo entre lecturas (latencia de la conexión)
        public volatile bool PorBluetooth;
        // Para la prueba de alcance: lecturas por segundo, cortes y los últimos 60 segundos
        public volatile int LecturasPorSeg, Cortes, MejorPorSeg;
        public readonly int[] Ultimos60 = new int[60];
        public volatile int PosUltimos;
        public DateTime UltimaLectura = DateTime.MinValue;
        Thread hilo;

        public void Iniciar(string ruta)
        {
            Detener();
            Activo = true;
            hilo = new Thread(() => Bucle(ruta)) { IsBackground = true, Name = "Prueba del control" };
            hilo.Start();
        }

        public void Detener() { Activo = false; Recibiendo = false; }

        void Bucle(string ruta)
        {
            var inf = ObtenerInfo(ruta);
            if (inf == null) { Activo = false; return; }
            try
            {
                var h = CreateFile(ruta, GENERIC_READ | GENERIC_WRITE, SHARE_RW, IntPtr.Zero, OPEN_EXISTING, OVERLAPPED, IntPtr.Zero);
                if (h.IsInvalid) { h.Dispose(); Activo = false; return; }
                PorBluetooth = inf.Bluetooth;
                var cron = System.Diagnostics.Stopwatch.StartNew();
                var ultimos = new Queue<double>();
                double anterior = -1, inicioSeg = 0; int cuentaSeg = 0;
                using (var fs = new FileStream(h, FileAccess.ReadWrite, inf.Entrada, true))
                {
                    var buf = new byte[inf.Entrada];
                    Task<int> t = null;
                    while (Activo)
                    {
                        if (t == null) t = fs.ReadAsync(buf, 0, buf.Length);
                        bool listo;
                        try { listo = t.Wait(500); } catch { break; }      // error de lectura: el control se desconectó
                        if (!listo)
                        {
                            Recibiendo = false;
                            // Sin datos: el segundo cuenta como 0 lecturas (señal cortada)
                            double ah = cron.Elapsed.TotalMilliseconds;
                            if (ah - inicioSeg >= 1000) { LecturasPorSeg = cuentaSeg; Ultimos60[PosUltimos % 60] = cuentaSeg; PosUltimos++; cuentaSeg = 0; inicioSeg = ah; }
                            continue;                                       // sigue esperando la misma lectura
                        }
                        int leidos = t.Result; t = null;
                        if (leidos <= 0) break;
                        double ahora = cron.Elapsed.TotalMilliseconds;
                        UltimaLectura = DateTime.Now;
                        // Cortes: más de 150 ms sin recibir nada (con buena señal llegan cada pocos ms)
                        if (anterior >= 0 && ahora - anterior > 150) Cortes++;
                        cuentaSeg++;
                        if (ahora - inicioSeg >= 1000)
                        {
                            LecturasPorSeg = cuentaSeg;
                            if (cuentaSeg > MejorPorSeg) MejorPorSeg = cuentaSeg;
                            Ultimos60[PosUltimos % 60] = cuentaSeg; PosUltimos++;
                            cuentaSeg = 0; inicioSeg = ahora;
                        }
                        if (anterior >= 0)
                        {
                            ultimos.Enqueue(ahora - anterior);
                            if (ultimos.Count > 250) ultimos.Dequeue();
                            if (ultimos.Count % 10 == 0 || ultimos.Count == 250)
                            {
                                double suma = 0, suma2 = 0;
                                foreach (var x in ultimos) { suma += x; suma2 += x * x; }
                                double media = suma / ultimos.Count;
                                IntervaloMs = (float)media;
                                VariacionMs = (float)Math.Sqrt(Math.Max(0, suma2 / ultimos.Count - media * media));
                            }
                        }
                        anterior = ahora;
                        int o;
                        if (buf[0] == 0x31) o = 2; else if (buf[0] == 0x01) o = 1; else continue;
                        if (buf[0] == 0x01 && inf.Bluetooth)
                        {   // modo básico por Bluetooth
                            LX = buf[1]; LY = buf[2]; RX = buf[3]; RY = buf[4];
                            B0 = buf[5]; B1 = buf[6]; B2 = buf[7]; L2 = buf[8]; R2 = buf[9];
                        }
                        else
                        {
                            LX = buf[o]; LY = buf[o + 1]; RX = buf[o + 2]; RY = buf[o + 3];
                            L2 = buf[o + 4]; R2 = buf[o + 5];
                            B0 = buf[o + 7]; B1 = buf[o + 8]; B2 = buf[o + 9];
                        }
                        Recibiendo = true;
                    }
                }
            }
            catch { }
            Recibiendo = false;
            Activo = false;
        }
    }
}
