import DefaultTheme from 'vitepress/theme'
import './custom.css'
import CustomLayout from './CustomLayout.vue'
import AiSkillCallout from './AiSkillCallout.vue'
import { followMovedAnchor } from './movedAnchors'

export default {
  extends: DefaultTheme,
  Layout: CustomLayout,
  enhanceApp({ app }) {
    // The "an AI skill covers this" callout at the end of the error-reference pages (marten#6223)
    app.component('AiSkillCallout', AiSkillCallout)

    if (typeof window !== 'undefined') followMovedAnchor(window.location)
  }
}
