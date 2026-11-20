import { createApp } from 'vue'
import { createPinia } from 'pinia'
import './style.css'
import App from './App.vue'
import { initAppearance } from './lib/appearance'

initAppearance()

createApp(App).use(createPinia()).mount('#app')
