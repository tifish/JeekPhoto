package com.tinyfish.jeekphoto.ui

import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier

@Composable
fun OfflineContent(onOpenViewer: () -> Unit, modifier: Modifier = Modifier) {
    CenterMessage("在文件夹右上角的菜单里选“离线保存”，照片会下载到手机上，没有网络也能看。", modifier)
}
