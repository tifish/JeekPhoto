package com.tinyfish.jeekphoto.ui

import android.text.format.Formatter
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.produceState
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.unit.dp
import com.tinyfish.jeekphoto.data.LocalPhoto
import com.tinyfish.jeekphoto.data.LocalPhotoInfo
import com.tinyfish.jeekphoto.data.readLocalPhotoInfo
import java.time.format.DateTimeFormatter
import java.util.Locale

private val photoInfoDateFormat = DateTimeFormatter.ofPattern("uuuu年M月d日 HH:mm:ss", Locale.ROOT)

@Composable
internal fun LocalPhotoInfoSheet(photo: LocalPhoto) {
    val context = LocalContext.current
    val details by produceState<LocalPhotoInfo?>(null, photo.uri) {
        value = readLocalPhotoInfo(context, photo)
    }
    Column(
        Modifier.fillMaxWidth().verticalScroll(rememberScrollState()).padding(horizontal = 20.dp)
            .navigationBarsPadding().padding(bottom = 24.dp).testTag("localPhotoInfoSheet"),
    ) {
        Text("照片信息", style = MaterialTheme.typography.titleLarge, modifier = Modifier.padding(bottom = 8.dp))
        InfoLine("文件", photo.name.ifBlank { "未知" })
        val info = details
        if (info == null) {
            CircularProgressIndicator(Modifier.padding(16.dp))
            return@Column
        }
        info.date?.let { InfoLine(info.dateLabel, it.format(photoInfoDateFormat)) }
        if (info.width != null && info.height != null) InfoLine("尺寸", "${info.width} × ${info.height} 像素")
        info.sizeBytes?.let { InfoLine("大小", Formatter.formatFileSize(context, it)) }
        info.path?.let { InfoLine("路径", it) }
        info.camera?.let { InfoLine("相机", it) }
        info.lens?.let { InfoLine("镜头", it) }
        info.exposure?.let { InfoLine("参数", it) }
        if (info.width == null && info.sizeBytes == null) {
            Text("无法读取尺寸和文件大小。", color = MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.padding(top = 8.dp))
        }
    }
}
