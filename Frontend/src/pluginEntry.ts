import BridgeSettingsPage from './views/BridgeSettingsPage.vue';

export const pluginConfig = {
  name: 'MSLX.Plugin.AstrBotBridge',
  version: '1.0.0',

  // 注入路由：新增一级菜单「AstrBot 联动」
  routes: [
    {
      path: '/mslx-plugin-astrbot-bridge',
      name: 'MslxAstrBotBridgeBase',
      component: 'HOST_LAYOUT',
      meta: { title: 'AstrBot 联动', icon: 'chat', roleCode: ['admin'] },
      children: [
        {
          path: '',
          name: 'MslxAstrBotBridgePage',
          component: BridgeSettingsPage,
          meta: { title: 'AstrBot 联动', hidden: true, roleCode: ['admin'] }
        }
      ]
    }
  ],

  extensions: []
};
