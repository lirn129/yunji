import { createApp } from 'vue'
import { createPinia } from 'pinia'
import './style.css'
import App from './App.vue'
import { initAppearance } from './lib/appearance'

initAppearance()

// Android WebView 是 edge-to-edge 绘制，需要给状态栏留出空间
if (/Android/i.test(navigator.userAgent)) {
  document.documentElement.classList.add('is-android')
}

createApp(App).use(createPinia()).mount('#app')
