// Optional Win32 Vulkan swap-chain smoke test. No global installation or layer changes.
#pragma once
#define VK_NO_PROTOTYPES
#include <vulkan_core.h>
#include <vulkan_win32.h>

static int RunVulkan(HWND window, Callbacks callbacks, int index)
{
    HMODULE loader=LoadLibraryExW(L"vulkan-1.dll",nullptr,LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!loader) return 17;
    auto resolve=reinterpret_cast<PFN_vkGetInstanceProcAddr>(GetProcAddress(loader,"vkGetInstanceProcAddr"));
    if (!resolve) return 17;
    VkInstance instance{};
#define VK_FUNC(name) auto name=reinterpret_cast<PFN_##name>(resolve(instance,#name)); if (!name) return 17
#define VK_TRY(call) do { VkResult r=(call); if (r != VK_SUCCESS && r != VK_SUBOPTIMAL_KHR) return Failure(18,#call,r); } while (0)
    VK_FUNC(vkCreateInstance);
    const char* extensions[]={VK_KHR_SURFACE_EXTENSION_NAME,VK_KHR_WIN32_SURFACE_EXTENSION_NAME};
    VkInstanceCreateInfo ci{VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO};
    ci.enabledExtensionCount=2;
    ci.ppEnabledExtensionNames=extensions;
    VK_TRY(vkCreateInstance(&ci,nullptr,&instance));
    VK_FUNC(vkDestroyInstance);
    VK_FUNC(vkCreateWin32SurfaceKHR);
    VK_FUNC(vkDestroySurfaceKHR);
    VK_FUNC(vkEnumeratePhysicalDevices);
    VK_FUNC(vkGetPhysicalDeviceProperties);
    VK_FUNC(vkGetPhysicalDeviceQueueFamilyProperties);
    VK_FUNC(vkGetPhysicalDeviceSurfaceSupportKHR);
    VK_FUNC(vkGetPhysicalDeviceSurfaceCapabilitiesKHR);
    VK_FUNC(vkGetPhysicalDeviceSurfaceFormatsKHR);
    VK_FUNC(vkCreateDevice);
    VK_FUNC(vkDestroyDevice);
    VK_FUNC(vkGetDeviceQueue);
    VK_FUNC(vkCreateSwapchainKHR);
    VK_FUNC(vkDestroySwapchainKHR);
    VK_FUNC(vkGetSwapchainImagesKHR);
    VK_FUNC(vkCreateCommandPool);
    VK_FUNC(vkDestroyCommandPool);
    VK_FUNC(vkAllocateCommandBuffers);
    VK_FUNC(vkResetCommandBuffer);
    VK_FUNC(vkBeginCommandBuffer);
    VK_FUNC(vkCmdPipelineBarrier);
    VK_FUNC(vkCmdClearColorImage);
    VK_FUNC(vkEndCommandBuffer);
    VK_FUNC(vkCreateSemaphore);
    VK_FUNC(vkDestroySemaphore);
    VK_FUNC(vkAcquireNextImageKHR);
    VK_FUNC(vkQueueSubmit);
    VK_FUNC(vkQueuePresentKHR);
    VK_FUNC(vkDeviceWaitIdle);
    VkSurfaceKHR surface{};
    VkDevice device{};
    VkSwapchainKHR chain{};
    VkSemaphore ready{},done{};
    VkCommandPool pool{};
    int result=[&]() -> int {
        VkWin32SurfaceCreateInfoKHR surfaceInfo{VK_STRUCTURE_TYPE_WIN32_SURFACE_CREATE_INFO_KHR};
        surfaceInfo.hinstance=GetModuleHandleW(nullptr);
        surfaceInfo.hwnd=window;
        VK_TRY(vkCreateWin32SurfaceKHR(instance,&surfaceInfo,nullptr,&surface));
        uint32_t count=0;
        VK_TRY(vkEnumeratePhysicalDevices(instance,&count,nullptr));
        if (index<0 || static_cast<uint32_t>(index)>=count) return 15;
        std::vector<VkPhysicalDevice> gpu(count);
        VK_TRY(vkEnumeratePhysicalDevices(instance,&count,gpu.data()));
        VkPhysicalDevice physical=gpu[index];
        VkPhysicalDeviceProperties props{};
        vkGetPhysicalDeviceProperties(physical,&props);
        printf("GPU: %s\n",props.deviceName);
        if (props.deviceType==VK_PHYSICAL_DEVICE_TYPE_CPU) return 15;
        vkGetPhysicalDeviceQueueFamilyProperties(physical,&count,nullptr);
        std::vector<VkQueueFamilyProperties> families(count);
        vkGetPhysicalDeviceQueueFamilyProperties(physical,&count,families.data());
        uint32_t family=0;
        for (;family<count;++family)
        {
            VkBool32 supported=VK_FALSE;
            VK_TRY(vkGetPhysicalDeviceSurfaceSupportKHR(physical,family,surface,&supported));
            if (supported && (families[family].queueFlags & VK_QUEUE_GRAPHICS_BIT)) break;
        }
        if (family==count) return 15;
        float priority=1.0f;
        VkDeviceQueueCreateInfo qci{VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO};
        qci.queueFamilyIndex=family;
        qci.queueCount=1;
        qci.pQueuePriorities=&priority;
        const char* deviceExtension=VK_KHR_SWAPCHAIN_EXTENSION_NAME;
        VkDeviceCreateInfo dci{VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO};
        dci.queueCreateInfoCount=1;
        dci.pQueueCreateInfos=&qci;
        dci.enabledExtensionCount=1;
        dci.ppEnabledExtensionNames=&deviceExtension;
        VK_TRY(vkCreateDevice(physical,&dci,nullptr,&device));
        VkQueue queue{};
        vkGetDeviceQueue(device,family,0,&queue);
        VkSurfaceCapabilitiesKHR caps{};
        VK_TRY(vkGetPhysicalDeviceSurfaceCapabilitiesKHR(physical,surface,&caps));
        if (!(caps.supportedUsageFlags&VK_IMAGE_USAGE_TRANSFER_DST_BIT)) return 18;
        VK_TRY(vkGetPhysicalDeviceSurfaceFormatsKHR(physical,surface,&count,nullptr));
        if (!count) return 18;
        std::vector<VkSurfaceFormatKHR> formats(count);
        VK_TRY(vkGetPhysicalDeviceSurfaceFormatsKHR(physical,surface,&count,formats.data()));
        VkSwapchainCreateInfoKHR sci{VK_STRUCTURE_TYPE_SWAPCHAIN_CREATE_INFO_KHR};
        sci.surface=surface;
        sci.minImageCount=caps.minImageCount;
        sci.imageFormat=formats[0].format==VK_FORMAT_UNDEFINED ? VK_FORMAT_B8G8R8A8_UNORM : formats[0].format;
        sci.imageColorSpace=formats[0].colorSpace;
        sci.imageExtent=caps.currentExtent;
        if (sci.imageExtent.width==UINT32_MAX) sci.imageExtent=caps.minImageExtent;
        if (!sci.imageExtent.width || !sci.imageExtent.height) return 18;
        sci.imageArrayLayers=1;
        sci.imageUsage=VK_IMAGE_USAGE_TRANSFER_DST_BIT;
        sci.preTransform=caps.currentTransform;
        sci.compositeAlpha=VK_COMPOSITE_ALPHA_OPAQUE_BIT_KHR;
        sci.presentMode=VK_PRESENT_MODE_FIFO_KHR;
        sci.clipped=VK_TRUE;
        VK_TRY(vkCreateSwapchainKHR(device,&sci,nullptr,&chain));
        VK_TRY(vkGetSwapchainImagesKHR(device,chain,&count,nullptr));
        std::vector<VkImage> images(count);
        VK_TRY(vkGetSwapchainImagesKHR(device,chain,&count,images.data()));
        VkCommandPoolCreateInfo pci{VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO};
        pci.queueFamilyIndex=family;
        pci.flags=VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT;
        VK_TRY(vkCreateCommandPool(device,&pci,nullptr,&pool));
        VkCommandBufferAllocateInfo aci{VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO};
        aci.commandPool=pool;
        aci.commandBufferCount=1;
        VkCommandBuffer command{};
        VK_TRY(vkAllocateCommandBuffers(device,&aci,&command));
        VkSemaphoreCreateInfo sem{VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO};
        VK_TRY(vkCreateSemaphore(device,&sem,nullptr,&ready));
        VK_TRY(vkCreateSemaphore(device,&sem,nullptr,&done));
        return CheckFrames("Vulkan",callbacks,[&]() -> int {
            uint32_t i=0;
            VK_TRY(vkAcquireNextImageKHR(device,chain,2000000000ULL,ready,VK_NULL_HANDLE,&i));
            if (i>=images.size()) return 18;
            VK_TRY(vkResetCommandBuffer(command,0));
            VkCommandBufferBeginInfo begin{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
            VK_TRY(vkBeginCommandBuffer(command,&begin));
            VkImageMemoryBarrier b{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER};
            b.image=images[i];
            b.srcQueueFamilyIndex=b.dstQueueFamilyIndex=VK_QUEUE_FAMILY_IGNORED;
            b.subresourceRange={VK_IMAGE_ASPECT_COLOR_BIT,0,1,0,1};
            b.newLayout=VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
            b.dstAccessMask=VK_ACCESS_TRANSFER_WRITE_BIT;
            vkCmdPipelineBarrier(command,VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT,VK_PIPELINE_STAGE_TRANSFER_BIT,
                0,0,nullptr,0,nullptr,1,&b);
            VkClearColorValue clear{{color[0],color[1],color[2],color[3]}};
            vkCmdClearColorImage(command,images[i],b.newLayout,&clear,1,&b.subresourceRange);
            b.oldLayout=b.newLayout;
            b.newLayout=VK_IMAGE_LAYOUT_PRESENT_SRC_KHR;
            b.srcAccessMask=VK_ACCESS_TRANSFER_WRITE_BIT;
            b.dstAccessMask=0;
            vkCmdPipelineBarrier(command,VK_PIPELINE_STAGE_TRANSFER_BIT,VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT,
                0,0,nullptr,0,nullptr,1,&b);
            VK_TRY(vkEndCommandBuffer(command));
            VkPipelineStageFlags stage=VK_PIPELINE_STAGE_TRANSFER_BIT;
            VkSubmitInfo submit{VK_STRUCTURE_TYPE_SUBMIT_INFO};
            submit.waitSemaphoreCount=submit.commandBufferCount=submit.signalSemaphoreCount=1;
            submit.pWaitSemaphores=&ready;
            submit.pWaitDstStageMask=&stage;
            submit.pCommandBuffers=&command;
            submit.pSignalSemaphores=&done;
            VK_TRY(vkQueueSubmit(queue,1,&submit,VK_NULL_HANDLE));
            VkPresentInfoKHR present{VK_STRUCTURE_TYPE_PRESENT_INFO_KHR};
            present.waitSemaphoreCount=present.swapchainCount=1;
            present.pWaitSemaphores=&done;
            present.pSwapchains=&chain;
            present.pImageIndices=&i;
            VK_TRY(vkQueuePresentKHR(queue,&present));
            VK_TRY(vkDeviceWaitIdle(device));
            return 0;
        });
    }();
    if (device)
    {
        vkDeviceWaitIdle(device);
        if (ready) vkDestroySemaphore(device,ready,nullptr);
        if (done) vkDestroySemaphore(device,done,nullptr);
        if (pool) vkDestroyCommandPool(device,pool,nullptr);
        if (chain) vkDestroySwapchainKHR(device,chain,nullptr);
        vkDestroyDevice(device,nullptr);
    }
    if (surface) vkDestroySurfaceKHR(instance,surface,nullptr);
    vkDestroyInstance(instance,nullptr);
    FreeLibrary(loader);
    return result;
#undef VK_FUNC
#undef VK_TRY
}
