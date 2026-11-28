package com.yuduki.vmonitor

import android.app.Activity
import android.app.PendingIntent
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.graphics.Color
import android.hardware.usb.UsbAccessory
import android.hardware.usb.UsbManager
import android.media.MediaCodec
import android.media.MediaFormat
import android.os.Bundle
import android.os.ParcelFileDescriptor
import android.view.*
import android.widget.FrameLayout
import android.widget.TextView
import java.io.*
import java.nio.ByteBuffer
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import kotlin.concurrent.thread

// USB Accessory(AOA)でPCと直接通信。TCP/UDP/adbは使いません。
class MainActivity : Activity(), SurfaceHolder.Callback {
    private lateinit var root: FrameLayout
    private lateinit var sv: SurfaceView
    private lateinit var msg: TextView
    private lateinit var usb: UsbManager
    @Volatile private var out: DataOutputStream? = null
    @Volatile private var session = false
    @Volatile private var surfaceReady = false
    @Volatile private var videoW = 0
    @Volatile private var videoH = 0
    @Volatile private var codec: MediaCodec? = null
    private var pfd: ParcelFileDescriptor? = null
    private val writer = Executors.newSingleThreadExecutor()
    private val ACTION_PERM = "com.yuduki.vmonitor.USB_PERMISSION"

    private val permReceiver = object : BroadcastReceiver() {
        override fun onReceive(c: Context, i: Intent) {
            if (i.action == ACTION_PERM && i.getBooleanExtra(UsbManager.EXTRA_PERMISSION_GRANTED, false)) {
                val a = i.getParcelableExtra(UsbManager.EXTRA_ACCESSORY, UsbAccessory::class.java)
                if (a != null) openAccessory(a)
            }
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        usb = getSystemService(UsbManager::class.java)
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        root = FrameLayout(this).apply { setBackgroundColor(Color.BLACK) }
        sv = SurfaceView(this)
        root.addView(sv, FrameLayout.LayoutParams(-1, -1))
        msg = TextView(this).apply {
            text = "PCとUSBでつないでください"; setTextColor(Color.GRAY); textSize = 20f; gravity = Gravity.CENTER
        }
        root.addView(msg, FrameLayout.LayoutParams(-1, -1))
        setContentView(root)
        window.insetsController?.let {
            it.hide(WindowInsets.Type.systemBars())
            it.systemBarsBehavior = WindowInsetsController.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
        }
        sv.holder.addCallback(this)
        sv.setOnTouchListener { v, e -> sendTouch(e, v.width.toFloat(), v.height.toFloat()); true }
        root.addOnLayoutChangeListener { _, _, _, _, _, _, _, _, _ -> if (videoW > 0) applyLayout() }
        registerReceiver(permReceiver, IntentFilter(ACTION_PERM), Context.RECEIVER_NOT_EXPORTED)
        handleIntent(intent)
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        handleIntent(intent)
    }

    override fun onResume() {
        super.onResume()
        if (!session) usb.accessoryList?.firstOrNull()?.let { tryOpen(it) }
    }

    override fun onDestroy() {
        try { unregisterReceiver(permReceiver) } catch (_: Exception) {}
        try { pfd?.close() } catch (_: IOException) {}
        stopDecoder()
        super.onDestroy()
    }

    private fun handleIntent(i: Intent?) {
        if (i?.action == UsbManager.ACTION_USB_ACCESSORY_ATTACHED) {
            i.getParcelableExtra(UsbManager.EXTRA_ACCESSORY, UsbAccessory::class.java)?.let { tryOpen(it) }
        }
    }

    private fun tryOpen(a: UsbAccessory) {
        if (session) return
        if (usb.hasPermission(a)) {
            openAccessory(a)
        } else {
            val pi = PendingIntent.getBroadcast(
                this, 0, Intent(ACTION_PERM).setPackage(packageName),
                PendingIntent.FLAG_MUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
            )
            usb.requestPermission(a, pi)
        }
    }

    @Synchronized
    private fun openAccessory(a: UsbAccessory) {
        if (session) return
        val fd = usb.openAccessory(a) ?: return
        pfd = fd
        session = true
        thread(isDaemon = true) { runSession(fd) }
    }

    override fun surfaceCreated(h: SurfaceHolder) { surfaceReady = true }
    override fun surfaceChanged(h: SurfaceHolder, f: Int, w: Int, hh: Int) {}
    override fun surfaceDestroyed(h: SurfaceHolder) { surfaceReady = false }

    // 映像のアスペクト比を保って中央に配置(タッチ座標はSurfaceView基準で0..1)
    private fun applyLayout() {
        val rw = root.width; val rh = root.height
        if (rw == 0 || rh == 0 || videoW == 0) return
        val s = minOf(rw.toFloat() / videoW, rh.toFloat() / videoH)
        sv.layoutParams = FrameLayout.LayoutParams((videoW * s).toInt(), (videoH * s).toInt(), Gravity.CENTER)
    }

    private fun startDecoder(w: Int, h: Int) {
        val latch = CountDownLatch(1)
        videoW = w; videoH = h
        runOnUiThread { msg.visibility = View.GONE; applyLayout(); latch.countDown() }
        latch.await()
        var wait = 0
        while (!surfaceReady && wait++ < 100) Thread.sleep(30)
        val f = MediaFormat.createVideoFormat("video/avc", w, h)
        f.setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
        f.setInteger(MediaFormat.KEY_PRIORITY, 0)
        val c = MediaCodec.createDecoderByType("video/avc")
        c.configure(f, sv.holder.surface, null, 0)
        c.start()
        codec = c
        thread(isDaemon = true) {
            val info = MediaCodec.BufferInfo()
            try {
                while (codec === c) {
                    val i = c.dequeueOutputBuffer(info, 10_000)
                    if (i >= 0) c.releaseOutputBuffer(i, true)
                }
            } catch (_: Exception) {}
        }
    }

    private fun stopDecoder() {
        val c = codec ?: return
        codec = null
        try { c.stop() } catch (_: Exception) {}
        try { c.release() } catch (_: Exception) {}
        videoW = 0; videoH = 0
        runOnUiThread { msg.visibility = View.VISIBLE }
    }

    // 受信: [len(4,BE)][type(1)][payload]  type0=H.264 1フレーム(Annex-B), type1=初期化(width int, height int)
    private fun runSession(fd: ParcelFileDescriptor) {
        var pts = 0L
        try {
            val inp = DataInputStream(BufferedInputStream(FileInputStream(fd.fileDescriptor), 16384))
            out = DataOutputStream(BufferedOutputStream(FileOutputStream(fd.fileDescriptor), 16384))
            while (true) {
                val n = inp.readInt()
                val type = inp.readUnsignedByte()
                val buf = ByteArray(n - 1)
                inp.readFully(buf)
                if (type == 1) {
                    val bb = ByteBuffer.wrap(buf)
                    stopDecoder()
                    startDecoder(bb.int, bb.int)
                } else if (type == 0) {
                    val c = codec ?: continue
                    val idx = c.dequeueInputBuffer(20_000)
                    if (idx >= 0) {
                        val ib = c.getInputBuffer(idx)!!
                        ib.clear(); ib.put(buf)
                        c.queueInputBuffer(idx, 0, buf.size, pts, 0)
                        pts += 16_666
                    }
                }
            }
        } catch (_: Exception) {
        } finally {
            out = null
            try { fd.close() } catch (_: IOException) {}
            pfd = null
            stopDecoder()
            session = false
        }
    }

    // 1イベント15バイト: action(0=down,1=move,2=up) id tool(0=指,1=ペン) x y pressure(float BE, x/yは映像内0..1)
    private fun sendTouch(e: MotionEvent, w: Float, h: Float) {
        val o = out ?: return
        if (w <= 0f || h <= 0f) return
        fun enc(act: Int, i: Int): ByteArray {
            val bb = ByteBuffer.allocate(15)
            bb.put(act.toByte())
            bb.put(e.getPointerId(i).toByte())
            bb.put(if (e.getToolType(i) == MotionEvent.TOOL_TYPE_STYLUS) 1 else 0)
            bb.putFloat((e.getX(i) / w).coerceIn(0f, 1f))
            bb.putFloat((e.getY(i) / h).coerceIn(0f, 1f))
            bb.putFloat(e.getPressure(i).coerceIn(0f, 1f))
            return bb.array()
        }
        val msgs: List<ByteArray> = when (e.actionMasked) {
            MotionEvent.ACTION_DOWN, MotionEvent.ACTION_POINTER_DOWN -> listOf(enc(0, e.actionIndex))
            MotionEvent.ACTION_MOVE -> (0 until e.pointerCount).map { enc(1, it) }
            MotionEvent.ACTION_UP, MotionEvent.ACTION_POINTER_UP -> listOf(enc(2, e.actionIndex))
            MotionEvent.ACTION_CANCEL -> (0 until e.pointerCount).map { enc(2, it) }
            else -> return
        }
        writer.execute {
            try { synchronized(o) { msgs.forEach { o.write(it) }; o.flush() } } catch (_: IOException) {}
        }
    }
}
